using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.EventSystems;

namespace HostBootstrap
{
    public static class BBBootstrap
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
        private static void OnBeforeSplashScreen()
        {
            try { UnityEngine.Rendering.SplashScreen.Stop(UnityEngine.Rendering.SplashScreen.StopBehavior.StopImmediate); } catch { }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void OnAfterSceneLoad()
        {
            var go = new GameObject("BBHostController");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<BBHostBehaviour>();
        }
    }

    public class BBAdvGfxShadowLock : MonoBehaviour
    {
        public static int TargetSize = 0; // 0=Off (untouched), 1024=Medium, 2048=High
        private Camera _cam;
        private int _reupgradeLogCount = 0;

        private void Awake()
        {
            _cam = GetComponent<Camera>();
        }

        private void OnPreRender()
        {
            int target = TargetSize;
            if (target <= 0) return;
            if (_cam == null) _cam = GetComponent<Camera>();
            if (_cam == null) return;
            var shRt = _cam.targetTexture;
            if (shRt == null || shRt.name != "shadow") return;
            if (shRt.width == target && shRt.height == target) return;

            int oldW = shRt.width;
            int oldH = shRt.height;
            var shFmt = shRt.format;
            int shDepth = shRt.depth;
            var shFilter = shRt.filterMode;
            var shWrap = shRt.wrapMode;
            var shAA = shRt.antiAliasing;
            try
            {
                shRt.Release();
                shRt.width = target;
                shRt.height = target;
                shRt.format = shFmt;
                shRt.depth = shDepth;
                shRt.filterMode = shFilter;
                shRt.wrapMode = shWrap;
                shRt.antiAliasing = shAA;
                shRt.Create();
                _cam.targetTexture = shRt;
                if (_reupgradeLogCount < 3)
                {
                    _reupgradeLogCount++;
                    Debug.Log($"[BBHost-Gfx] ShadowCamera OnPreRender resized 'shadow': {oldW}x{oldH} -> {shRt.width}x{shRt.height} [{_reupgradeLogCount}/3]");
                }
            }
            catch (Exception ex)
            {
                if (_reupgradeLogCount < 3)
                {
                    _reupgradeLogCount++;
                    Debug.LogWarning($"[BBHost-Gfx] ShadowCamera OnPreRender resize failed: {ex.Message} [{_reupgradeLogCount}/3]");
                }
            }
        }
    }

    public class BBHostBehaviour : MonoBehaviour
    {
        public static BBHostBehaviour Instance { get; private set; }
        private static Texture2D s_borderlessCursorTex = null;
        private bool _debugEnabled = false;
        private bool _debugOverlayVisible = false;
        // PC Graphics Enhancements (PlayerPrefs BBGfx_*, all default Off=0)
        private int _gfxNativeRes = 0;       // 0=Off, 1=On
        private int _gfxShadowRes = 0;       // 0=Off, 1=Medium(1024), 2=High(2048)
        private int _gfxQualityBoost = 0;    // 0=Off, 1=Medium, 2=High
        private int _gfxWaterReflLevel = 0;  // 0=Off, 1=Low, 2=Medium, 3=High
        private bool _gfxOrigQualityCaptured = false;
        private AnisotropicFiltering _origAniso;
        private int _origMasterTexLimit;
        private float _origLodBias;
        private int _origPixelLights;
        private ShadowResolution _origShadowRes;
        private int _origShadowCascades;
        private ShadowProjection _origShadowProj;
        private string _lastAdvGfxDiagKey = "";
        private float _advGfxPollTimer = 0f;
        private sealed class RtOrigState
        {
            public int Width;
            public int Height;
            public RenderTextureFormat Format;
            public int Depth;
            public int AA;
            public FilterMode Filter;
            public TextureWrapMode Wrap;
        }
        private readonly Dictionary<int, RtOrigState> _origSceneRTStates = new Dictionary<int, RtOrigState>();
        private readonly Dictionary<int, RtOrigState> _origShadowRTStates = new Dictionary<int, RtOrigState>();
        private sealed class WaterReflGroup
        {
            public string SceneName;
            public float PlaneY;
            public float LeaderArea;
            public Renderer Leader;
            public MonoBehaviour LeaderComponent;
            public readonly List<Renderer> Members = new List<Renderer>();
            public Texture LastSharedTex = null;
            public float OrigStrength = -1f;
            public bool Configured = false;
        }
        private readonly List<WaterReflGroup> _advGfxWaterReflGroups = new List<WaterReflGroup>();
        private readonly HashSet<int> _advGfxWaterReflMemberIds = new HashSet<int>();
        private readonly Plane[] _advGfxFrustumPlanes = new Plane[6];
        private float _advGfxWaterReflVerifyTimer = -1f;
        private int _advGfxLastActiveGroupCount = -1;
        private readonly HashSet<string> _advGfxLoggedOtherWaterScenes = new HashSet<string>();
        private readonly HashSet<string> _advGfxLoggedLayerMaskScenes = new HashSet<string>();
        private readonly Dictionary<string, int> _advGfxSceneReflectMasks = new Dictionary<string, int>();
        private Type _advGfxSprType = null;
        private bool _advGfxSprTypeLookedUp = false;
        private FieldInfo _advGfxSprRtFi = null;
        private FieldInfo _advGfxSprRtBlurFi = null;
        private bool _advGfxSprFieldsLookedUp = false;
        private float _fpsAccum = 0f;
        private int _fpsFrames = 0;
        private float _fpsValue = 0f;
        private float _frameMsValue = 0f;
        private Texture2D _debugBgTex = null;
        private GUIStyle _debugBoxStyle = null;
        private GUIStyle _debugTextStyle = null;

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)]
        private static extern bool SetWindowText(IntPtr hWnd, string lpString);

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const long WS_POPUP = 0x80000000L;
        private const long WS_VISIBLE = 0x10000000L;
        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_BORDER = 0x00800000L;
        private const long WS_DLGFRAME = 0x00400000L;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_MINIMIZEBOX = 0x00020000L;
        private const long WS_MAXIMIZEBOX = 0x00010000L;
        private const long WS_SYSMENU = 0x00080000L;
        private const long WS_OVERLAPPEDWINDOW = 0x00CF0000L;
        private const long WS_EX_DLGMODALFRAME = 0x00000001L;
        private const long WS_EX_WINDOWEDGE = 0x00000100L;
        private const long WS_EX_CLIENTEDGE = 0x00000200L;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOOWNERZORDER = 0x0200;

        private IntPtr _hwnd = IntPtr.Zero;

        private IntPtr GetGameHwnd()
        {
            if (_hwnd != IntPtr.Zero) return _hwnd;
            IntPtr h = GetActiveWindow();
            if (h == IntPtr.Zero)
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fg, out uint pid);
                    if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
                        h = fg;
                }
            }
            if (h != IntPtr.Zero) _hwnd = h;
            return _hwnd;
        }

        private static Texture2D EnsureBorderlessCursorTex()
        {
            if (s_borderlessCursorTex != null) return s_borderlessCursorTex;
            var tex = new Texture2D(32, 32, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            var pixels = new Color32[32 * 32];
            // Draw crisp 32x32 white pointer arrow with 1px black outline, hotspot at top-left (0,0)
            int[] widths = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 9, 6, 6, 5, 5, 4, 3, 2 };
            int[] starts = { 0, 0, 0, 0, 0, 0, 0, 0, 0,  0,  0,  0,  0,  0, 0, 0, 6, 6, 7, 7, 8, 8 };
            bool[,] mask = new bool[32, 32];
            for (int r = 0; r < widths.Length; r++)
            {
                for (int c = starts[r]; c < starts[r] + widths[r]; c++)
                {
                    if (c >= 0 && c < 32) mask[r, c] = true;
                }
            }
            var white = new Color32(255, 255, 255, 255);
            var black = new Color32(0, 0, 0, 255);
            for (int r = 0; r < 32; r++)
            {
                for (int c = 0; c < 32; c++)
                {
                    Color32 col = new Color32(0, 0, 0, 0);
                    if (mask[r, c])
                    {
                        bool edge = (r == 0 || c == 0 || !mask[r - 1, c] || !mask[r + 1, c] || !mask[r, c - 1] || !mask[r, c + 1]);
                        col = edge ? black : white;
                    }
                    pixels[(31 - r) * 32 + c] = col;
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            s_borderlessCursorTex = tex;
            return s_borderlessCursorTex;
        }

        public void SyncCursorModeForDisplay()
        {
            int mode = PlayerPrefs.GetInt("BB_DisplayMode", 0);
            if (mode == 0)
            {
                Cursor.SetCursor(EnsureBorderlessCursorTex(), Vector2.zero, CursorMode.ForceSoftware);
            }
            else
            {
                Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
            }
        }
        private string GetArg(string key, string defaultVal = "")
        {
            string prefix = key + "=";
            foreach (var arg in Environment.GetCommandLineArgs())
            {
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return arg.Substring(prefix.Length).Trim('"');
            }
            return defaultVal;
        }

        private IEnumerator Start()
        {
            Instance = this;
            string managedFallback = Path.Combine(Application.dataPath, "Managed");
            string hotDir = GetArg("-bb-hotupdate", managedFallback);
            string dummyDir = GetArg("-bb-dummy", managedFallback);
            string outPng = GetArg("-bb-png", "");
            float autoQuitSec = -1f;
            float.TryParse(GetArg("-bb-autoquit", "-1"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out autoQuitSec);
            bool tapStart = Array.Exists(Environment.GetCommandLineArgs(), a => a.Equals("-bb-tapstart", StringComparison.OrdinalIgnoreCase));
            _debugEnabled = Array.Exists(Environment.GetCommandLineArgs(), a =>
                a.Equals("-bb-debug", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("-bb-fps", StringComparison.OrdinalIgnoreCase));
            if (_debugEnabled)
            {
                _debugOverlayVisible = true;
                Debug.Log("[BBHost-Debug] Debug overlay enabled via -bb-debug (F3 to toggle)");
            }
            CaptureOriginalQualitySettings();
            LoadPcGraphicsPrefs();
            ApplyPcGraphicsQualityOverrides();
            ApplyFirstInstallDefaults();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnAdvGfxSceneLoaded;

            // Satisfy ImportGate / GameConfigs.GetImportFolder() on Windows
            string importDir = Path.Combine(Application.persistentDataPath, "import_folder");
            Application.runInBackground = true;
            Input.simulateMouseWithTouches = true;
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
            ApplyDisplayModeFromPrefs();
            try
            {
                var criImpl = Type.GetType("CriWareRuntime.CriWareImpl, CriWareImpl");
                criImpl?.GetMethod("ProbeAndInit", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                if (Array.Exists(Environment.GetCommandLineArgs(), a => a.Equals("-bb-test-usm", StringComparison.OrdinalIgnoreCase)))
                {
                    var manaImpl = Type.GetType("CriWareRuntime.CriManaImpl, CriWareImpl");
                    var dummyPlayer = new object();
                    bool ok = (bool)(manaImpl?.GetMethod("SetFile", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, new object[] { dummyPlayer, null, "10007_guide_1.usm", 0 }) ?? false);
                    if (ok) manaImpl?.GetMethod("Prepare", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, new object[] { dummyPlayer });
                    Debug.Log("[BBHost-CriManaTest] SetFile+Prepare 10007_guide_1.usm ok=" + ok);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[BBHost-CriWare] Probe err: " + ex.Message);
            }
            System.Net.ServicePointManager.ServerCertificateValidationCallback = (s, c, ch, e) => true;
            Directory.CreateDirectory(importDir);
            File.WriteAllText(Path.Combine(Application.persistentDataPath, "BlackBeaconImport.path"), importDir);

            // Stage plain-JSON update_version_md5 from Resources/bundle_version_md5 (DES-CBC)
            // and merge all staged CDN/APK .ab files from StreamingAssets/assetbundles
            try
            {
                string updDir = Path.Combine(Application.persistentDataPath, "update");
                Directory.CreateDirectory(updDir);
                string updMd5Path = Path.Combine(updDir, "update_version_md5");
                var bv = Resources.Load<TextAsset>("bundle_version_md5");
                if (bv != null)
                {
                    byte[] enc = Convert.FromBase64String(bv.text);
                    string jsonStr;
                    using (var des = new System.Security.Cryptography.DESCryptoServiceProvider
                    {
                        Key = System.Text.Encoding.UTF8.GetBytes("mnzoighu"),
                        IV = System.Text.Encoding.UTF8.GetBytes("mgoizunh")
                    })
                    using (var ms = new MemoryStream())
                    using (var cs = new System.Security.Cryptography.CryptoStream(ms, des.CreateDecryptor(), System.Security.Cryptography.CryptoStreamMode.Write))
                    {
                        cs.Write(enc, 0, enc.Length);
                        cs.FlushFinalBlock();
                        jsonStr = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                    }

                    var root = LitJson.JsonMapper.ToObject(jsonStr);
                    var versions = root["Versions"];
                    string abDir = Path.Combine(Application.streamingAssetsPath, "assetbundles");
                    int added = 0;
                    if (versions != null && versions.IsObject && Directory.Exists(abDir))
                    {
                        var dict = (System.Collections.IDictionary)versions;
                        foreach (string abFile in Directory.GetFiles(abDir))
                        {
                            string ext = Path.GetExtension(abFile).ToLowerInvariant();
                            if (ext != ".ab" && ext != ".acf" && ext != ".acb" && ext != ".awb" && ext != ".usm" && ext != ".mp4") continue;
                            string name = Path.GetFileName(abFile);
                            if (!dict.Contains(name))
                            {
                                var entry = new LitJson.JsonData();
                                entry["Md5"] = "";
                                entry["Size"] = new FileInfo(abFile).Length;
                                entry["ResCategory"] = 0;
                                entry["Language"] = null;
                                versions[name] = entry;
                                added++;
                            }
                        }
                        root["Count"] = versions.Count;
                    }
                    File.WriteAllText(updMd5Path, root.ToJson());
                    Debug.Log($"[BBHost] Staged update_version_md5 (total={versions?.Count ?? 0}, added_cdn={added}) -> {updMd5Path}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BBHost] Failed staging update_version_md5: {ex}");
            }

            Debug.Log($"[BBHost] Starting. GraphicsDevice={SystemInfo.graphicsDeviceType} ({SystemInfo.graphicsDeviceVersion})");

            var bclSkip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "mscorlib", "System", "System.Core", "System.Xml", "System.Data",
                "System.Drawing", "System.Numerics", "System.Runtime.Serialization",
                "System.Configuration", "System.Net.Http", "System.Xml.Linq",
                "System.IO.Compression", "System.IO.Compression.FileSystem",
                "System.Transactions", "System.ComponentModel.Composition",
                "System.EnterpriseServices", "System.ServiceModel.Internals",
                "netstandard"
            };

            var loadedAssemblies = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var n = asm.GetName().Name;
                if (!string.IsNullOrEmpty(n)) loadedAssemblies[n] = asm;
            }

            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                var reqName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(reqName)) return null;
                if (loadedAssemblies.TryGetValue(reqName, out var existing)) return existing;

                if (bclSkip.Contains(reqName) ||
                    reqName.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase) ||
                    reqName.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase) ||
                    reqName.StartsWith("System", StringComparison.OrdinalIgnoreCase) ||
                    reqName.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                foreach (var dir in new[] { hotDir, dummyDir })
                {
                    if (!Directory.Exists(dir)) continue;
                    string candidate = Path.Combine(dir, reqName + ".dll");
                    if (!File.Exists(candidate))
                        candidate = Directory.GetFiles(dir, $"*_{reqName}.dll").FirstOrDefault();
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                    {
                        Debug.Log($"[BBHost] AssemblyResolve: {reqName} <- {Path.GetFileName(candidate)}");
                        var a = Assembly.Load(File.ReadAllBytes(candidate));
                        loadedAssemblies[reqName] = a;
                        return a;
                    }
                }
                Debug.LogWarning($"[BBHost] AssemblyResolve FAILED: {args.Name}");
                return null;
            };

            // Hot-update and SDK DLLs are injected into Managed/ + ScriptingAssemblies.json
            // so Unity's native MonoManager loads and registers them at startup.
            Assembly gameUpdateAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "GameUpdate", StringComparison.OrdinalIgnoreCase));
            if (gameUpdateAsm == null)
            {
                var t = Type.GetType("GameToLua.LoadDll, GameUpdate");
                if (t != null) gameUpdateAsm = t.Assembly;
            }
            Debug.Log($"[BBHost] GameUpdate assembly from AppDomain: {(gameUpdateAsm != null ? gameUpdateAsm.FullName : "NULL")}");

            if (gameUpdateAsm == null)
            {
                Debug.LogError("[BBHost] GameUpdate assembly not found!");
                Application.Quit(1);
                yield break;
            }

            // Diagnostic: verify DownloadCfgSetting deserializes from 968d4b4462c21c21efa8980ee8c7ba21.ab
            try
            {
                string cfgAbPath = Path.Combine(Application.streamingAssetsPath, "assetbundles", "968d4b4462c21c21efa8980ee8c7ba21.ab");
                var cfgAb = AssetBundle.LoadFromFile(cfgAbPath);
                var cfgObj = cfgAb != null ? cfgAb.LoadAsset("assets/product/ui/config/downloadcfgsetting.asset") : null;
                Debug.Log($"[BBHost-Diag] 968d4b44 ab={(cfgAb != null)}, cfgObj={(cfgObj != null ? cfgObj.GetType().FullName : "NULL")}");
                if (cfgObj != null)
                {
                    var t = cfgObj.GetType();
                    foreach (var fn in new[] { "CheckDefaultFolderInfos", "List", "DownloadAwardList", "DownloadMovieList", "SDKLanguageInfos" })
                    {
                        var v = t.GetField(fn)?.GetValue(cfgObj) as Array;
                        Debug.Log($"[BBHost-Diag]   {fn}: {(v != null ? v.Length.ToString() : "NULL")}");
                    }
                }
                if (cfgAb != null) cfgAb.Unload(true);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BBHost-Diag] cfgAb test failed: {ex}");
            }

            try
            {
                var loadDllType = gameUpdateAsm.GetType("GameToLua.LoadDll");
                Debug.Log($"[BBHost] Found GameToLua.LoadDll: {loadDllType != null}");
                if (loadDllType != null)
                {
                    var bootGo = new GameObject("LoadDll");
                    bootGo.AddComponent(loadDllType);
                    Debug.Log("[BBHost] Added GameToLua.LoadDll component to LoadDll GameObject.");
                    StartCoroutine(GuardGuideMgrRoutine());
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[BBHost] Exception instantiating GameToLua.LoadDll: {ex}");
            }

            float elapsed = 0f;
            bool forcedOfflineSkip = false;
            bool loggedInputDiag = false;
            bool didTapStart = false;
            while (autoQuitSec <= 0f || elapsed < autoQuitSec)
            {
                elapsed += Time.unscaledDeltaTime;
                if (!forcedOfflineSkip && elapsed >= 3.0f && gameUpdateAsm != null)
                {
                    forcedOfflineSkip = true;
                    var cuType = gameUpdateAsm.GetType("GameToLua.CheckUpdate");
                    var gcType = gameUpdateAsm.GetType("Game.GameConfigs");
                    var idxField = cuType?.GetField("s_CurTaskIndex", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    var finField = cuType?.GetField("s_IsFinish", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var abmField = gcType?.GetField("AddressBundleMissing", BindingFlags.Static | BindingFlags.Public);
                    Debug.Log($"[BBHost-Boot] At 3s: CheckUpdate.s_CurTaskIndex={idxField?.GetValue(null)}, s_IsFinish={finField?.GetValue(null)}, AddressBundleMissing={abmField?.GetValue(null)}");
                    if (finField != null && !(bool)finField.GetValue(null))
                    {
                        Debug.Log("[BBHost-Boot] Bypassing remote CheckUpdate -> setting CheckUpdate.s_IsFinish = true to enter LoadInitDatas()");
                        finField.SetValue(null, true);
                    }
                }
                if (!loggedInputDiag && elapsed >= 6.0f)
                {
                    loggedInputDiag = true;
                    var es = UnityEngine.EventSystems.EventSystem.current;
                    Debug.Log($"[BBHost-InputDiag] EventSystem.current={(es != null ? es.name : "NULL")}, currentInputModule={(es != null && es.currentInputModule != null ? es.currentInputModule.GetType().Name : "NULL")}, simulateMouseWithTouches={Input.simulateMouseWithTouches}");
                    Debug.Log($"[BBHost-Cursor] Cursor.visible={Cursor.visible}, Cursor.lockState={Cursor.lockState}");
                    var uiWait = GameObject.Find("UIWaiting(Clone)");
                    if (uiWait != null)
                    {
                        uiWait.SetActive(false);
                        Debug.Log("[BBHost-InputDiag] Cleared stuck boot UIWaiting(Clone) -> SetActive(false)");
                    }
                    if (autoQuitSec <= 0f && !tapStart)
                    {
                        Debug.Log("[BBHost] Interactive mode: staying open indefinitely.");
                        yield break;
                    }
                }
                if (tapStart && !didTapStart && elapsed >= 7.0f)
                {
                    didTapStart = true;
                    var es = UnityEngine.EventSystems.EventSystem.current;
                    if (es != null)
                    {
                        var ped = new UnityEngine.EventSystems.PointerEventData(es);
                        ped.position = new Vector2(Screen.width * 0.5f, Screen.height * 0.17f);
                        var res = new System.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                        es.RaycastAll(ped, res);
                        Debug.Log($"[BBHost-TapStart] RaycastAll at ({ped.position.x:F0},{ped.position.y:F0}) hits={res.Count}");
                        for (int i = 0; i < Mathf.Min(res.Count, 5); i++)
                            Debug.Log($"[BBHost-TapStart]   Hit[{i}]: {res[i].gameObject.name}");
                        if (res.Count > 0)
                        {
                            var clickTarget = UnityEngine.EventSystems.ExecuteEvents.GetEventHandler<UnityEngine.EventSystems.IPointerClickHandler>(res[0].gameObject) ?? res[0].gameObject;
                            Debug.Log($"[BBHost-TapStart] Executing pointerClick on '{clickTarget.name}'");
                            UnityEngine.EventSystems.ExecuteEvents.Execute(clickTarget, ped, UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
                        }
                    }
                }
                yield return null;
            }

            if (!string.IsNullOrEmpty(outPng))
            {
                ScreenCapture.CaptureScreenshot(outPng);
                Debug.Log($"[BBHost] Screenshot requested: {outPng}");
                yield return null;
                yield return null;
            }

            Debug.Log($"[BBHost] {autoQuitSec}s boot window complete, quitting.");
            Application.Quit(0);
        }

        private System.Collections.IEnumerator GuardGuideMgrRoutine()
        {
            const string luaGuard = @"
local doneGuide = false
_G._bb_is_zoom_tutorial_tbl = function(obj, depth)
  depth = depth or 0
  if depth > 3 or obj == nil then return false end
  if type(obj) == 'string' then
    local l = string.lower(obj)
    return string.find(l, 'pinch', 1, true) ~= nil
        or string.find(l, 'free view', 1, true) ~= nil
        or string.find(l, 'top-down', 1, true) ~= nil
        or string.find(l, 'scroll wheel', 1, true) ~= nil
        or string.find(obj, '自由视角', 1, true) ~= nil
        or string.find(obj, '俯视角', 1, true) ~= nil
        or string.find(obj, '双指', 1, true) ~= nil
  end
  if type(obj) ~= 'table' then return false end
  for k, v in pairs(obj) do
    if type(v) == 'string' or type(v) == 'table' then
      if _G._bb_is_zoom_tutorial_tbl(v, depth + 1) then return true end
    end
  end
  return false
end
_G._bb_should_skip_zoom_guide = function(guide_id, cfg_tbl)
  if cfg_tbl and _G._bb_is_zoom_tutorial_tbl(cfg_tbl, 0) then return true end
  if _G._bb_last_story_ended_id == 201102 then
    local rid = nil
    pcall(function()
      local rm = TowerMgr and TowerMgr.get_cur_room and TowerMgr:get_cur_room()
      rid = rm and rm.v_room_id
    end)
    if rid == 101101 or rid == 101102 then return true end
  end
  return false
end
if GuideMgr then
  if GuideMgr.recove_guide and not GuideMgr._bb_recove_guarded then
    GuideMgr._bb_recove_guarded = true
    local orig = GuideMgr.recove_guide
    GuideMgr.recove_guide = function(self, ui_name)
      local ok, err = pcall(orig, self, ui_name)
      if not ok then
        UnityEngine.Debug.LogWarning('[BBHost] Guarded GuideMgr.recove_guide: ' .. tostring(err))
      end
    end
  end
  if GuideMgr.enter_guide and not GuideMgr._bb_enter_guarded then
    GuideMgr._bb_enter_guarded = true
    local orig_eg = GuideMgr.enter_guide
    GuideMgr.enter_guide = function(self, guide_id, step_id, ...)
      local cfg = (self.v_guide_cfg and self.v_guide_cfg[guide_id]) or (self.v_ui_guide_cfg and self.v_ui_guide_cfg[guide_id])
      if _G._bb_should_skip_zoom_guide(guide_id, cfg) then
        UnityEngine.Debug.Log('[BBHost-Guide] Auto-skipped zoom/free-view tutorial guide_id=' .. tostring(guide_id))
        if self.complete_guide then pcall(self.complete_guide, self, guide_id) end
        if self.finish_guide then pcall(self.finish_guide, self, guide_id, false, true) end
        if SceneMgr and SceneMgr.c2gs_call_scene then pcall(SceneMgr.c2gs_call_scene, SceneMgr, 'on_guide_finished', guide_id) end
        return
      end
      return orig_eg(self, guide_id, step_id, ...)
    end
  end
  doneGuide = true
end
if Global and Global.sound_mgr then
  local sm = Global.sound_mgr
  if sm.check_objectsource_cuesheet and not sm._bb_cuesheet_guarded then
    sm._bb_cuesheet_guarded = true
    local orig_cs = sm.check_objectsource_cuesheet
    sm.check_objectsource_cuesheet = function(self, cuesheet, add_or_remove)
      if not cuesheet then return end
      return orig_cs(self, cuesheet, add_or_remove)
    end
  end
  if sm.change_sound_speed and not sm._bb_speed_guarded then
    sm._bb_speed_guarded = true
    local orig_sp = sm.change_sound_speed
    sm.change_sound_speed = function(self, speed, impact_sound_type, impact_sound_volume)
      if not self.v_source_effect or not self.v_source_effect.player or not self.v_source_bgm or not self.v_source_bgm.player then
        return
      end
      pcall(orig_sp, self, speed, impact_sound_type, impact_sound_volume)
    end
  end
  if sm.change_story_sound_speed and not sm._bb_story_speed_guarded then
    sm._bb_story_speed_guarded = true
    local orig_ssp = sm.change_story_sound_speed
    sm.change_story_sound_speed = function(self, speed, target_type)
      local src = self.get_sound_source_by_type and self:get_sound_source_by_type(target_type)
      if not src or not src.player then return end
      pcall(orig_ssp, self, speed, target_type)
    end
  end
  if sm.reset_story_sound_speed and not sm._bb_reset_story_speed_guarded then
    sm._bb_reset_story_speed_guarded = true
    local orig_rssp = sm.reset_story_sound_speed
    sm.reset_story_sound_speed = function(self, target_type)
      local src = self.get_sound_source_by_type and self:get_sound_source_by_type(target_type)
      if not src or not src.player then return end
      pcall(orig_rssp, self, target_type)
    end
  end
end
local function _bb_guard_graphic_guide(m)
  if type(m) ~= 'table' then return end
  if m.play_cir_video and not m._bb_video_guarded then
    m._bb_video_guarded = true
    local orig_play = m.play_cir_video
    m.play_cir_video = function(self, video_path)
      local ok, err = pcall(orig_play, self, video_path)
      if not ok then
        UnityEngine.Debug.LogWarning('[BBHost] Guarded graphic_guide_main.play_cir_video: ' .. tostring(err))
      end
    end
  end
  if m.ui_on_show and not m._bb_gg_show_guarded then
    m._bb_gg_show_guarded = true
    local orig_show = m.ui_on_show
    m.ui_on_show = function(self, guide_id, ...)
      local cfg = nil
      if guide_id and ShareRes and ShareRes.create then
        local okc, res = pcall(ShareRes.create, 'graphic_guide.graphic_guide', guide_id)
        if okc and type(res) == 'table' then cfg = res end
      end
      if _G._bb_should_skip_zoom_guide and _G._bb_should_skip_zoom_guide(guide_id, cfg) then
        CS.UnityEngine.Debug.Log('[BBHost-Guide] Auto-skipped graphic_guide zoom tutorial id=' .. tostring(guide_id))
        if GuideMgr and GuideMgr.complete_guide and guide_id then pcall(GuideMgr.complete_guide, GuideMgr, guide_id) end
        if self.ui_hide then pcall(self.ui_hide, self) end
        return
      end
      return orig_show(self, guide_id, ...)
    end
  end
end
_G._bb_set_radio_visual = function(tog, selected)
  if not tog then return end
  tog:SetIsOnWithoutNotify(selected)
  tog.interactable = not selected
  if tog.graphic then
    tog.graphic.gameObject:SetActive(selected)
  end
  local chk = tog.transform:Find('Check')
  if chk then
    chk.gameObject:SetActive(selected)
  end
end
local function _bb_inject_action_cam_setting(ui_obj)
  if not ui_obj or not ui_obj.v_uiobjects then return end
  local page = ui_obj.v_uiobjects.PageOther
  local _bb_syncing_toggles = false
  local function _bb_sync_3d_toggles(togShoulder, togDep, tog3d)
    _bb_syncing_toggles = true
    local is3d = (CS.UnityEngine.PlayerPrefs.GetInt('BB_3DView', 0) == 1)
    if is3d then
      _G._bb_set_radio_visual(togShoulder, false)
      _G._bb_set_radio_visual(togDep, false)
      _G._bb_set_radio_visual(tog3d, true)
    else
      local nativeMode = nil
      if BattleSettingMgr and BattleSettingMgr.get_camera_view_type then
        local okm, vm = pcall(function() return BattleSettingMgr:get_camera_view_type() end)
        if okm then nativeMode = vm end
      end
      local isDep = (Config and Config.SETTING and Config.SETTING.CAMERA_VIEW_TYPE and nativeMode == Config.SETTING.CAMERA_VIEW_TYPE.DEPRESSION)
                 or (nativeMode == nil and togDep and togDep.isOn)
      _G._bb_set_radio_visual(tog3d, false)
      _G._bb_set_radio_visual(togShoulder, not isDep)
      _G._bb_set_radio_visual(togDep, isDep)
    end
    _bb_syncing_toggles = false
  end
  local cvt = ui_obj.v_uiobjects.CameraViewType or ui_obj.v_uiobjects.CameraViewType_
  if not cvt then return end
  local layout = cvt.transform:Find('Layout')
  if not layout then return end
  local shoulderGO = ui_obj.v_uiobjects.CameraViewType_Shoulder
  if not shoulderGO then
    local st = layout:Find('CameraViewType_Shoulder_')
    if st then shoulderGO = st.gameObject end
  end
  local depGO = ui_obj.v_uiobjects.CameraViewType_Depression
  if not depGO then
    local dt = layout:Find('CameraViewType_Depression_')
    if dt then depGO = dt.gameObject end
  end
  if not shoulderGO then return end
  local togShoulder = shoulderGO:GetComponent(typeof(CS.UnityEngine.UI.Toggle))
  local togDep = depGO and depGO:GetComponent(typeof(CS.UnityEngine.UI.Toggle)) or nil
  local existing = layout:Find('CameraViewType_3DView_')
  if existing then
    local tog3d = existing:GetComponent(typeof(CS.UnityEngine.UI.Toggle))
    _bb_sync_3d_toggles(togShoulder, togDep, tog3d)
    return
  end
  do
    local rt = shoulderGO:GetComponent(typeof(CS.UnityEngine.RectTransform))
    local rectStr = rt and string.format('%.0fx%.0f', rt.rect.width, rt.rect.height) or 'nil'
    local cg = shoulderGO:GetComponentInParent(typeof(CS.UnityEngine.CanvasGroup))
    local cgStr = cg and string.format('blocks=%s,int=%s', tostring(cg.blocksRaycasts), tostring(cg.interactable)) or 'none'
    local grs = shoulderGO:GetComponentsInChildren(typeof(CS.UnityEngine.UI.Graphic), true)
    local gList = {}
    if grs then
      for i = 0, grs.Length - 1 do
        table.insert(gList, grs[i].gameObject.name .. ':' .. tostring(grs[i].raycastTarget))
      end
    end
    CS.UnityEngine.Debug.Log(string.format('[BBHost-3DView] Shoulder diag: rect=%s tog_int=%s group=%s cg=(%s) graphics=[%s]',
      rectStr,
      tostring(togShoulder and togShoulder.interactable),
      tostring(togShoulder and togShoulder.group and togShoulder.group.gameObject.name or 'nil'),
      cgStr,
      table.concat(gList, ',')))
  end
  local clone = CS.UnityEngine.Object.Instantiate(shoulderGO, layout)
  clone.name = 'CameraViewType_3DView_'
  clone:SetActive(true)
  clone.transform:SetSiblingIndex(2)
  local kong = layout:Find('Kong')
  if kong then kong.gameObject:SetActive(false) end
  local labelTr = clone.transform:Find('Label')
  if labelTr then
    local uText = labelTr:GetComponent(typeof(CS.UnityEngine.UI.Text))
    if uText then uText.text = '3D View' end
    if CS.TMPro and CS.TMPro.TMP_Text then
      local tText = labelTr:GetComponent(typeof(CS.TMPro.TMP_Text))
      if tText then tText.text = '3D View' end
    end
  end
  local sels = clone:GetComponentsInChildren(typeof(CS.UnityEngine.UI.Selectable), true)
  if sels then
    for i = 0, sels.Length - 1 do
      sels[i].interactable = true
    end
  end
  local cgs = clone:GetComponentsInChildren(typeof(CS.UnityEngine.CanvasGroup), true)
  if cgs then
    for i = 0, cgs.Length - 1 do
      cgs[i].blocksRaycasts = true
      cgs[i].interactable = true
      cgs[i].alpha = 1
    end
  end
  local grs = clone:GetComponentsInChildren(typeof(CS.UnityEngine.UI.Graphic), true)
  if grs then
    for i = 0, grs.Length - 1 do
      if grs[i].gameObject.name ~= 'Label' then
        grs[i].raycastTarget = true
      end
    end
  end
  local oldTriggers = clone:GetComponents(typeof(CS.UnityEngine.EventSystems.EventTrigger))
  if oldTriggers then
    for i = 0, oldTriggers.Length - 1 do
      CS.UnityEngine.Object.Destroy(oldTriggers[i])
    end
  end
  local tog3d = clone:GetComponent(typeof(CS.UnityEngine.UI.Toggle))
  if tog3d then
    tog3d.group = nil
    tog3d.interactable = true
    tog3d.onValueChanged = CS.UnityEngine.UI.Toggle.ToggleEvent()
  end
  if not _bb_syncing_toggles then
    -- Only wire PointerClick EventTriggers once when CameraViewType_3DView_ is first injected
  end
  local function _bb_add_pointer_click(go, cb)
    if not go then return end
    local et = go:GetComponent(typeof(CS.UnityEngine.EventSystems.EventTrigger))
    if not et then et = go:AddComponent(typeof(CS.UnityEngine.EventSystems.EventTrigger)) end
    local entry = CS.UnityEngine.EventSystems.EventTrigger.Entry()
    entry.eventID = CS.UnityEngine.EventSystems.EventTriggerType.PointerClick
    entry.callback:AddListener(function(ev) cb() end)
    et.triggers:Add(entry)
  end
  local function _bb_on_click_3d()
    if _bb_syncing_toggles then return end
    CS.UnityEngine.PlayerPrefs.SetInt('BB_3DView', 1)
    CS.UnityEngine.PlayerPrefs.Save()
    if BattleSettingMgr and BattleSettingMgr.set_camera_view_type and Config and Config.SETTING and Config.SETTING.CAMERA_VIEW_TYPE then
      pcall(function() BattleSettingMgr:set_camera_view_type(Config.SETTING.CAMERA_VIEW_TYPE.SHOULDER) end)
    end
    if Global and Global.camera and Config and Config.CAMERA_VIEW_TYPE then
      Global.camera.v_camera_mode = Config.CAMERA_VIEW_TYPE.SHOULDER
    end
    _bb_sync_3d_toggles(togShoulder, togDep, tog3d)
    if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
    if _G._bb_refresh_active_fight_hud then _G._bb_refresh_active_fight_hud() end
    CS.UnityEngine.Debug.Log('[BBHost-3DView] Selected 3D View (BB_3DView=1)')
  end
  local function _bb_on_click_free()
    if _bb_syncing_toggles then return end
    CS.UnityEngine.PlayerPrefs.SetInt('BB_3DView', 0)
    CS.UnityEngine.PlayerPrefs.Save()
    if BattleSettingMgr and BattleSettingMgr.set_camera_view_type and Config and Config.SETTING and Config.SETTING.CAMERA_VIEW_TYPE then
      pcall(function() BattleSettingMgr:set_camera_view_type(Config.SETTING.CAMERA_VIEW_TYPE.SHOULDER) end)
    end
    if Global and Global.camera and Config and Config.CAMERA_VIEW_TYPE then
      Global.camera.v_camera_mode = Config.CAMERA_VIEW_TYPE.SHOULDER
    end
    _bb_sync_3d_toggles(togShoulder, togDep, tog3d)
    if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
    if _G._bb_refresh_active_fight_hud then _G._bb_refresh_active_fight_hud() end
    CS.UnityEngine.Debug.Log('[BBHost-3DView] Selected Free View (BB_3DView=0)')
  end
  local function _bb_on_click_dep()
    if _bb_syncing_toggles then return end
    CS.UnityEngine.PlayerPrefs.SetInt('BB_3DView', 0)
    CS.UnityEngine.PlayerPrefs.Save()
    if BattleSettingMgr and BattleSettingMgr.set_camera_view_type and Config and Config.SETTING and Config.SETTING.CAMERA_VIEW_TYPE then
      pcall(function() BattleSettingMgr:set_camera_view_type(Config.SETTING.CAMERA_VIEW_TYPE.DEPRESSION) end)
    end
    if Global and Global.camera and Config and Config.CAMERA_VIEW_TYPE then
      Global.camera.v_camera_mode = Config.CAMERA_VIEW_TYPE.DEPRESSION
    end
    _bb_sync_3d_toggles(togShoulder, togDep, tog3d)
    if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
    if _G._bb_refresh_active_fight_hud then _G._bb_refresh_active_fight_hud() end
    CS.UnityEngine.Debug.Log('[BBHost-3DView] Selected Top-Down View (BB_3DView=0)')
  end
  _bb_add_pointer_click(clone, _bb_on_click_3d)
  _bb_add_pointer_click(shoulderGO, _bb_on_click_free)
  _bb_add_pointer_click(depGO, _bb_on_click_dep)
  _bb_sync_3d_toggles(togShoulder, togDep, tog3d)
  local layoutRt = layout:GetComponent(typeof(CS.UnityEngine.RectTransform))
  if layoutRt then
    CS.UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(layoutRt)
  end
  CS.UnityEngine.Debug.Log('[BBHost-3DView] Injected 3D View option into CameraViewType_')
end

local function _bb_inject_3d_sens_sliders(ui_obj)
  if not ui_obj or not ui_obj.v_uiobjects then return end
  local page = ui_obj.v_uiobjects.PageOther
  if not page then return end
  local comp = ui_obj.v_uicompents
  local baseSld = comp and (comp.CameraSensitivitySlider_sld or comp.CameraSensitivitySlider)
  if not baseSld then
    local slds = page:GetComponentsInChildren(typeof(CS.UnityEngine.UI.Slider), true)
    if slds then
      for i = 0, slds.Length - 1 do
        local s = slds[i]
        if s and string.find(s.gameObject.name, 'CameraSensitivity', 1, true) then
          baseSld = s
          break
        end
      end
    end
  end
  if not baseSld then return end
  local tr = baseSld.transform
  local baseRow = nil
  local contentTr = nil
  while tr and tr.parent do
    if tr.parent.name == 'Content' or tr.parent == page.transform then
      baseRow = tr.gameObject
      contentTr = tr.parent
      break
    end
    tr = tr.parent
  end
  if not baseRow or not contentTr then return end

  local function _bb_disable_lang_comp(go)
    local mbs = go:GetComponents(typeof(CS.UnityEngine.MonoBehaviour))
    if mbs then
      for i = 0, mbs.Length - 1 do
        local mb = mbs[i]
        if mb then
          local tn = tostring(mb:GetType().Name)
          if string.find(tn, 'Lang', 1, true) or string.find(tn, 'Local', 1, true) then
            mb.enabled = false
          end
        end
      end
    end
  end

  local function _bb_setup_sens_row(rowName, labelText, prefKey, siblingOffset, isX)
    local existing = contentTr:Find(rowName)
    if existing then return end
    local clone = CS.UnityEngine.Object.Instantiate(baseRow, contentTr)
    clone.name = rowName
    clone:SetActive(true)
    clone.transform:SetSiblingIndex(baseRow.transform:GetSiblingIndex() + siblingOffset)

    local sld = clone:GetComponentInChildren(typeof(CS.UnityEngine.UI.Slider), true)
    if not sld then return end
    sld.onValueChanged:RemoveAllListeners()
    sld.wholeNumbers = true
    sld.minValue = 1
    sld.maxValue = 30

    local valTxt = nil
    local labelTxt = nil
    local tmps = clone:GetComponentsInChildren(typeof(CS.TMPro.TMP_Text), true)
    if tmps then
      for i = 0, tmps.Length - 1 do
        local t = tmps[i]
        if t then
          local nm = t.gameObject.name
          if string.find(nm, 'Data', 1, true) or string.find(nm, 'Num', 1, true) or string.find(nm, 'Val', 1, true) or tonumber(t.text) ~= nil then
            valTxt = t
          elseif not labelTxt then
            labelTxt = t
          end
        end
      end
    end
    if not valTxt or not labelTxt then
      local uis = clone:GetComponentsInChildren(typeof(CS.UnityEngine.UI.Text), true)
      if uis then
        for i = 0, uis.Length - 1 do
          local t = uis[i]
          if t then
            local nm = t.gameObject.name
            if not valTxt and (string.find(nm, 'Data', 1, true) or string.find(nm, 'Num', 1, true) or string.find(nm, 'Val', 1, true) or tonumber(t.text) ~= nil) then
              valTxt = t
            elseif not labelTxt then
              labelTxt = t
            end
          end
        end
      end
    end
    if labelTxt then
      _bb_disable_lang_comp(labelTxt.gameObject)
      labelTxt.text = labelText
    end

    local curVal = CS.UnityEngine.PlayerPrefs.GetFloat(prefKey, 1.0)
    if curVal < 0.1 or curVal > 3.0 then curVal = 1.0 end
    sld:SetValueWithoutNotify(CS.UnityEngine.Mathf.RoundToInt(curVal * 10))
    if valTxt then valTxt.text = string.format('%.1f', curVal) end

    local function _apply(v)
      local iv = math.max(1, math.min(30, math.floor(v + 0.5)))
      local fv = iv / 10.0
      if valTxt then valTxt.text = string.format('%.1f', fv) end
      CS.UnityEngine.PlayerPrefs.SetFloat(prefKey, fv)
      CS.UnityEngine.PlayerPrefs.Save()
      local sx = isX and fv or CS.UnityEngine.PlayerPrefs.GetFloat('BB_3DSensX', 1.0)
      local sy = isX and CS.UnityEngine.PlayerPrefs.GetFloat('BB_3DSensY', 1.0) or fv
      if CS.HostBootstrap and CS.HostBootstrap.BBHostBehaviour and CS.HostBootstrap.BBHostBehaviour.Set3DSensitivity then
        CS.HostBootstrap.BBHostBehaviour.Set3DSensitivity(sx, sy)
      end
    end
    sld.onValueChanged:AddListener(_apply)

    local btns = clone:GetComponentsInChildren(typeof(CS.UnityEngine.UI.Button), true)
    if btns then
      local redBtn, addBtn = nil, nil
      for i = 0, btns.Length - 1 do
        local b = btns[i]
        if b then
          local bn = b.gameObject.name
          if string.find(bn, 'Reduce', 1, true) or string.find(bn, 'Sub', 1, true) or string.find(bn, 'Minus', 1, true) then
            redBtn = b
          elseif string.find(bn, 'Add', 1, true) or string.find(bn, 'Plus', 1, true) then
            addBtn = b
          end
        end
      end
      if redBtn then
        redBtn.onClick:RemoveAllListeners()
        redBtn.onClick:AddListener(function() sld.value = math.max(1, sld.value - 1) end)
      end
      if addBtn then
        addBtn.onClick:RemoveAllListeners()
        addBtn.onClick:AddListener(function() sld.value = math.min(30, sld.value + 1) end)
      end
    end
    CS.UnityEngine.Debug.Log('[BBHost-3DView] Injected sensitivity slider: ' .. rowName .. ' (' .. string.format('%.1f', curVal) .. ')')
  end

  _bb_setup_sens_row('BB_3DSensX_Row', '3D View Sensitivity X', 'BB_3DSensX', 1, true)
  _bb_setup_sens_row('BB_3DSensY_Row', '3D View Sensitivity Y', 'BB_3DSensY', 2, false)
  local crt = contentTr:GetComponent(typeof(CS.UnityEngine.RectTransform))
  if crt then CS.UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(crt) end
end

-- === Display Mode (Borderless vs Windowed) + Native Resolution Lock ===
local _bb_syncing_display = false
local function _bb_set_txt(tr, text)
  if not tr then return end
  if CS.TMPro and CS.TMPro.TMP_Text then
    local t = tr:GetComponent(typeof(CS.TMPro.TMP_Text))
    if t then t.text = text; return end
  end
  local u = tr:GetComponent(typeof(CS.UnityEngine.UI.Text))
  if u then u.text = text end
end
local function _bb_get_txt(tr)
  if not tr then return '' end
  if CS.TMPro and CS.TMPro.TMP_Text then
    local t = tr:GetComponent(typeof(CS.TMPro.TMP_Text))
    if t then return t.text or '' end
  end
  local u = tr:GetComponent(typeof(CS.UnityEngine.UI.Text))
  return u and (u.text or '') or ''
end

local function _bb_apply_display_mode_lua(isWindowed, w, h)
  local natW = CS.UnityEngine.Display.main.systemWidth
  local natH = CS.UnityEngine.Display.main.systemHeight
  if isWindowed then
    local ww = math.min(w or CS.UnityEngine.PlayerPrefs.GetInt('BB_WinResW', 1600), natW)
    local wh = math.min(h or CS.UnityEngine.PlayerPrefs.GetInt('BB_WinResH', 900), natH)
    if ww < 640 then ww = 1600 end
    if wh < 480 then wh = 900 end
    CS.UnityEngine.PlayerPrefs.SetInt('BB_DisplayMode', 1)
    CS.UnityEngine.PlayerPrefs.SetInt('BB_WinResW', ww)
    CS.UnityEngine.PlayerPrefs.SetInt('BB_WinResH', wh)
    CS.UnityEngine.PlayerPrefs.Save()
  else
    CS.UnityEngine.PlayerPrefs.SetInt('BB_DisplayMode', 0)
    CS.UnityEngine.PlayerPrefs.Save()
  end
  if CS.HostBootstrap and CS.HostBootstrap.BBHostBehaviour and CS.HostBootstrap.BBHostBehaviour.Instance then
    CS.HostBootstrap.BBHostBehaviour.Instance:ApplyDisplayModeFromPrefs()
  end
end

_G._bb_reapply_display_mode = function()
  local isWin = (CS.UnityEngine.PlayerPrefs.GetInt('BB_DisplayMode', 0) == 1)
  _bb_apply_display_mode_lua(isWin)
end

local function _bb_sync_display_mode_ui(ui_obj)
  if not ui_obj or not ui_obj.v_uiobjects then return end
  local dm = ui_obj._bb_display_mode_go
  local resRow = ui_obj._bb_res_row_go
  local isWin = (CS.UnityEngine.PlayerPrefs.GetInt('BB_DisplayMode', 0) == 1)
  local natW = CS.UnityEngine.Display.main.systemWidth
  local natH = CS.UnityEngine.Display.main.systemHeight
  if dm then
    _bb_syncing_display = true
    local bTog = dm.transform:Find('ShadowLayout/DisplayMode_Borderless_')
    local wTog = dm.transform:Find('ShadowLayout/DisplayMode_Windowed_')
    if bTog then _G._bb_set_radio_visual(bTog:GetComponent(typeof(CS.UnityEngine.UI.Toggle)), not isWin) end
    if wTog then _G._bb_set_radio_visual(wTog:GetComponent(typeof(CS.UnityEngine.UI.Toggle)), isWin) end
    _bb_syncing_display = false
  end
  -- Hide legacy SetQualityForWin_ dropdown and old Resolution_ row completely
  local sq = ui_obj.v_uiobjects.SetQualityForWin or (ui_obj.v_object and ui_obj.v_object.transform:Find('SafeArea/Page/ModeQuality_/Scroll View/Viewport/Content/Resolution_/ResolutionLayout/SetQualityForWin_'))
  if sq then
    local sqGo = sq.gameObject or sq
    sqGo:SetActive(false)
  end
  local oldResRow = ui_obj.v_uiobjects.Resolution or (dm and dm.transform.parent and dm.transform.parent:Find('Resolution_'))
  if oldResRow then
    local oldGo = oldResRow.gameObject or oldResRow
    oldGo:SetActive(false)
  end
  if resRow then
    local cg = resRow:GetComponent(typeof(CS.UnityEngine.CanvasGroup))
    if not cg then cg = resRow:AddComponent(typeof(CS.UnityEngine.CanvasGroup)) end
    local titleTr = resRow.transform:Find('Title')
    if titleTr then
      local tComp = titleTr:GetComponentInChildren(typeof(CS.TMPro.TMP_Text), true) or titleTr:GetComponentInChildren(typeof(CS.UnityEngine.UI.Text), true)
      if tComp then
        tComp.text = isWin and 'Resolution' or string.format('Resolution (%dx%d Native)', natW, natH)
      end
    end
    local ww = math.min(CS.UnityEngine.PlayerPrefs.GetInt('BB_WinResW', 1600), natW)
    local wh = math.min(CS.UnityEngine.PlayerPrefs.GetInt('BB_WinResH', 900), natH)
    if not isWin then
      cg.alpha = 0.5
      cg.interactable = false
      cg.blocksRaycasts = false
      ww, wh = natW, natH
    else
      cg.alpha = 1.0
      cg.interactable = true
      cg.blocksRaycasts = true
    end
    local sLayout = resRow.transform:Find('ShadowLayout')
    if sLayout and ui_obj._bb_res_opts then
      _bb_syncing_display = true
      for _, opt in ipairs(ui_obj._bb_res_opts) do
        local isSel = (opt.w == ww and opt.h == wh)
        _G._bb_set_radio_visual(opt.tog, isSel)
      end
      _bb_syncing_display = false
    end
  end
end

local function _bb_inject_display_mode_setting(ui_obj)
  if not ui_obj or not ui_obj.v_uiobjects then return end
  if ui_obj._bb_display_mode_go then
    _bb_sync_display_mode_ui(ui_obj)
    return
  end
  local sqRow = ui_obj.v_uiobjects.ShadowQuality
  if not sqRow then return end
  local content = sqRow.transform.parent
  if not content then return end
  local existing = content:Find('DisplayMode_')
  if existing then
    ui_obj._bb_display_mode_go = existing.gameObject
    local er = content:Find('BB_ResolutionRow_')
    if er then ui_obj._bb_res_row_go = er.gameObject end
    _bb_sync_display_mode_ui(ui_obj)
    return
  end
  local clone = CS.UnityEngine.Object.Instantiate(sqRow, content)
  clone.name = 'DisplayMode_'
  clone:SetActive(true)
  local resRow = content:Find('Resolution_')
  if resRow then
    clone.transform:SetSiblingIndex(resRow:GetSiblingIndex())
  else
    clone.transform:SetSiblingIndex(1)
  end
  ui_obj._bb_display_mode_go = clone
  local titleTr = clone.transform:Find('Title')
  if titleTr then
    local tComp = titleTr:GetComponentInChildren(typeof(CS.TMPro.TMP_Text), true) or titleTr:GetComponentInChildren(typeof(CS.UnityEngine.UI.Text), true)
    if tComp then tComp.text = 'Display Mode' end
  end
  local sLayout = clone.transform:Find('ShadowLayout')
  if sLayout then
    local opt1 = sLayout:Find('ShadowLow_') or sLayout:GetChild(0)
    local opt2 = sLayout:Find('ShadowMid_') or sLayout:GetChild(1)
    for i = 0, sLayout.childCount - 1 do
      local c = sLayout:GetChild(i)
      if c ~= opt1 and c ~= opt2 then c.gameObject:SetActive(false) end
    end
    local function _setup_dm_opt(optTr, newName, labelText, isWinOpt)
      if not optTr then return end
      optTr.gameObject.name = newName
      optTr.gameObject:SetActive(true)
      local lbl = optTr:Find('Label')
      if lbl then _bb_set_txt(lbl, labelText) end
      local tog = optTr:GetComponent(typeof(CS.UnityEngine.UI.Toggle))
      if tog then
        tog.group = nil
        tog.interactable = true
        tog.onValueChanged = CS.UnityEngine.UI.Toggle.ToggleEvent()
      end
      local oldEt = optTr.gameObject:GetComponents(typeof(CS.UnityEngine.EventSystems.EventTrigger))
      if oldEt then
        for j = 0, oldEt.Length - 1 do CS.UnityEngine.Object.Destroy(oldEt[j]) end
      end
      local et = optTr.gameObject:AddComponent(typeof(CS.UnityEngine.EventSystems.EventTrigger))
      local entry = CS.UnityEngine.EventSystems.EventTrigger.Entry()
      entry.eventID = CS.UnityEngine.EventSystems.EventTriggerType.PointerClick
      entry.callback:AddListener(function(ev)
        if _bb_syncing_display then return end
        _bb_apply_display_mode_lua(isWinOpt)
        _bb_sync_display_mode_ui(ui_obj)
      end)
      et.triggers:Add(entry)
    end
    _setup_dm_opt(opt1, 'DisplayMode_Borderless_', 'Borderless', false)
    _setup_dm_opt(opt2, 'DisplayMode_Windowed_', 'Windowed', true)
  end

  -- Build brand-new PC Resolution row replacing SetQualityForWin_
  local rClone = CS.UnityEngine.Object.Instantiate(sqRow, content)
  rClone.name = 'BB_ResolutionRow_'
  rClone:SetActive(true)
  rClone.transform:SetSiblingIndex(clone.transform:GetSiblingIndex() + 1)
  ui_obj._bb_res_row_go = rClone
  local rLayout = rClone.transform:Find('ShadowLayout')
  if rLayout then
    local natW = CS.UnityEngine.Display.main.systemWidth
    local natH = CS.UnityEngine.Display.main.systemHeight
    local candidates = { {1280,720}, {1366,768}, {1600,900}, {1920,1080}, {2560,1440}, {3840,2160} }
    local valid = {}
    for _, wh in ipairs(candidates) do
      if wh[1] <= natW and wh[2] <= natH then table.insert(valid, wh) end
    end
    if #valid == 0 then table.insert(valid, {natW, natH}) end
    local tmpl = (rLayout:Find('ShadowLow_') or rLayout:GetChild(0)).gameObject
    while rLayout.childCount < #valid do
      CS.UnityEngine.Object.Instantiate(tmpl, rLayout)
    end
    for i = 0, rLayout.childCount - 1 do
      rLayout:GetChild(i).gameObject:SetActive(false)
    end
    ui_obj._bb_res_opts = {}
    for idx, wh in ipairs(valid) do
      local optTr = rLayout:GetChild(idx - 1)
      local optGo = optTr.gameObject
      local rw, rh = wh[1], wh[2]
      optGo.name = string.format('BB_Res_%dx%d', rw, rh)
      optGo:SetActive(true)
      local lbl = optTr:Find('Label')
      if lbl then _bb_set_txt(lbl, string.format('%dx%d', rw, rh)) end
      local tog = optGo:GetComponent(typeof(CS.UnityEngine.UI.Toggle))
      if tog then
        tog.group = nil
        tog.interactable = true
        tog.onValueChanged = CS.UnityEngine.UI.Toggle.ToggleEvent()
      end
      local oldEt = optGo:GetComponents(typeof(CS.UnityEngine.EventSystems.EventTrigger))
      if oldEt then
        for j = 0, oldEt.Length - 1 do CS.UnityEngine.Object.Destroy(oldEt[j]) end
      end
      local et = optGo:AddComponent(typeof(CS.UnityEngine.EventSystems.EventTrigger))
      local entry = CS.UnityEngine.EventSystems.EventTrigger.Entry()
      entry.eventID = CS.UnityEngine.EventSystems.EventTriggerType.PointerClick
      entry.callback:AddListener(function(ev)
        if _bb_syncing_display then return end
        if CS.UnityEngine.PlayerPrefs.GetInt('BB_DisplayMode', 0) ~= 1 then return end
        CS.UnityEngine.Debug.Log(string.format('[BBHost-Display] Resolution -> %dx%d', rw, rh))
        _bb_apply_display_mode_lua(true, rw, rh)
        _bb_sync_display_mode_ui(ui_obj)
      end)
      et.triggers:Add(entry)
      table.insert(ui_obj._bb_res_opts, { w = rw, h = rh, tog = tog })
    end
  end

  _bb_sync_display_mode_ui(ui_obj)
  local cRt = content:GetComponent(typeof(CS.UnityEngine.RectTransform))
  if cRt then CS.UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(cRt) end
  CS.UnityEngine.Debug.Log('[BBHost-Display] Injected Display Mode + PC Resolution selector into Graphic settings')
end

local _bb_syncing_pc_gfx = false
local function _bb_sync_pc_gfx_ui(ui_obj)
  if not ui_obj or not ui_obj._bb_pc_gfx_rows then return end
  _bb_syncing_pc_gfx = true
  for _, row in ipairs(ui_obj._bb_pc_gfx_rows) do
    local cur = CS.UnityEngine.PlayerPrefs.GetInt(row.key, 0)
    for _, opt in ipairs(row.opts) do
      _G._bb_set_radio_visual(opt.tog, opt.val == cur)
    end
  end
  _bb_syncing_pc_gfx = false
end

local function _bb_inject_pc_gfx_settings(ui_obj)
  if not ui_obj or not ui_obj.v_uiobjects then return end
  if ui_obj._bb_pc_gfx_header_go then
    _bb_sync_pc_gfx_ui(ui_obj)
    return
  end
  local sqRow = ui_obj.v_uiobjects.ShadowQuality
  if not sqRow then return end
  local content = sqRow.transform.parent
  if not content then return end
  local existing = content:Find('BB_PCGfxHeader_')
  if existing then
    ui_obj._bb_pc_gfx_header_go = existing.gameObject
    _bb_sync_pc_gfx_ui(ui_obj)
    return
  end

  local hdr = CS.UnityEngine.Object.Instantiate(sqRow, content)
  hdr.name = 'BB_PCGfxHeader_'
  hdr:SetActive(true)
  hdr.transform:SetAsLastSibling()
  local hTitle = hdr.transform:Find('Title')
  if hTitle then
    local tComp = hTitle:GetComponentInChildren(typeof(CS.TMPro.TMP_Text), true) or hTitle:GetComponentInChildren(typeof(CS.UnityEngine.UI.Text), true)
    if tComp then
      tComp.text = 'PC Graphics Enhancements'
      pcall(function() tComp.color = CS.UnityEngine.Color(0.88, 0.76, 0.50, 1.0) end)
    end
  end
  local hLayout = hdr.transform:Find('ShadowLayout')
  if hLayout then hLayout.gameObject:SetActive(false) end
  local hLe = hdr:GetComponent(typeof(CS.UnityEngine.UI.LayoutElement))
  if not hLe then hLe = hdr:AddComponent(typeof(CS.UnityEngine.UI.LayoutElement)) end
  hLe.preferredHeight = 46
  ui_obj._bb_pc_gfx_header_go = hdr

  local specs = {
    { goName = 'BB_PCGfx_NativeRes_',    title = 'Native Scene Resolution', key = 'BBGfx_NativeRes',    items = { {'Off',0}, {'On',1} } },
    { goName = 'BB_PCGfx_ShadowRes_',    title = 'Shadow Resolution',       key = 'BBGfx_ShadowRes',    items = { {'Off',0}, {'Medium',1}, {'High',2} } },
    { goName = 'BB_PCGfx_QualityBoost_', title = 'Scene Quality Boost',     key = 'BBGfx_QualityBoost', items = { {'Off',0}, {'Medium',1}, {'High',2} } },
    { goName = 'BB_PCGfx_WaterRefl_',    title = 'Water Reflections',       key = 'BBGfx_WaterRefl',    items = { {'Off',0}, {'Low',1}, {'Medium',2}, {'High',3} } },
  }

  ui_obj._bb_pc_gfx_rows = {}
  for _, sp in ipairs(specs) do
    local rClone = CS.UnityEngine.Object.Instantiate(sqRow, content)
    rClone.name = sp.goName
    rClone:SetActive(true)
    rClone.transform:SetAsLastSibling()
    local rTitle = rClone.transform:Find('Title')
    if rTitle then
      local tComp = rTitle:GetComponentInChildren(typeof(CS.TMPro.TMP_Text), true) or rTitle:GetComponentInChildren(typeof(CS.UnityEngine.UI.Text), true)
      if tComp then tComp.text = sp.title end
    end
    local opts = {}
    local sLayout = rClone.transform:Find('ShadowLayout')
    if sLayout then
      local tmpl = (sLayout:Find('ShadowLow_') or sLayout:GetChild(0)).gameObject
      while sLayout.childCount < #sp.items do
        CS.UnityEngine.Object.Instantiate(tmpl, sLayout)
      end
      for i = 0, sLayout.childCount - 1 do
        sLayout:GetChild(i).gameObject:SetActive(false)
      end
      for idx, item in ipairs(sp.items) do
        local labelText, optVal = item[1], item[2]
        local optTr = sLayout:GetChild(idx - 1)
        local optGo = optTr.gameObject
        optGo.name = sp.goName .. labelText
        optGo:SetActive(true)
        local lbl = optTr:Find('Label')
        if lbl then _bb_set_txt(lbl, labelText) end
        local tog = optGo:GetComponent(typeof(CS.UnityEngine.UI.Toggle))
        if tog then
          tog.group = nil
          tog.interactable = true
          tog.onValueChanged = CS.UnityEngine.UI.Toggle.ToggleEvent()
        end
        local oldEt = optGo:GetComponents(typeof(CS.UnityEngine.EventSystems.EventTrigger))
        if oldEt then
          for j = 0, oldEt.Length - 1 do CS.UnityEngine.Object.Destroy(oldEt[j]) end
        end
        local et = optGo:AddComponent(typeof(CS.UnityEngine.EventSystems.EventTrigger))
        local entry = CS.UnityEngine.EventSystems.EventTrigger.Entry()
        entry.eventID = CS.UnityEngine.EventSystems.EventTriggerType.PointerClick
        entry.callback:AddListener(function(ev)
          if _bb_syncing_pc_gfx then return end
          CS.UnityEngine.PlayerPrefs.SetInt(sp.key, optVal)
          CS.UnityEngine.PlayerPrefs.Save()
          if CS.HostBootstrap and CS.HostBootstrap.BBHostBehaviour and CS.HostBootstrap.BBHostBehaviour.Instance then
            CS.HostBootstrap.BBHostBehaviour.Instance:ApplyPcGraphicsSettings()
          end
          _bb_sync_pc_gfx_ui(ui_obj)
        end)
        et.triggers:Add(entry)
        table.insert(opts, { val = optVal, tog = tog })
      end
    end
    table.insert(ui_obj._bb_pc_gfx_rows, { key = sp.key, opts = opts })
  end

  _bb_sync_pc_gfx_ui(ui_obj)
  local cRt = content:GetComponent(typeof(CS.UnityEngine.RectTransform))
  if cRt then CS.UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(cRt) end
  CS.UnityEngine.Debug.Log('[BBHost-Gfx] Injected PC Graphics Enhancements section into Graphic settings')
end

local function _bb_guard_ui_finger_guide(m)
  if type(m) ~= 'table' or m._bb_ufg_guarded then return end
  m._bb_ufg_guarded = true
  if m.on_camera_swipe_end then
    local orig_ocse = m.on_camera_swipe_end
    m.on_camera_swipe_end = function(self, msg, ...)
      if type(msg) ~= 'table' or type(msg.mm_x) ~= 'number' then
        if self and self.hide_ui_and_cell_drag_event then
          pcall(self.hide_ui_and_cell_drag_event, self)
        elseif self and self.ui_hide then
          pcall(self.ui_hide, self)
        end
        return
      end
      return orig_ocse(self, msg, ...)
    end
  end
  if m.on_camera_pinch_end then
    local orig_ocpe = m.on_camera_pinch_end
    m.on_camera_pinch_end = function(self, msg, ...)
      local ok, err = pcall(orig_ocpe, self, msg, ...)
      if not ok then
        if self and self.hide_ui_and_cell_drag_event then pcall(self.hide_ui_and_cell_drag_event, self) end
      end
    end
  end
end

_G._bb_on_scroll_during_finger_guide = function()
  if not UIMgr or not UIMgr.try_get_visible_ui then return end
  local ok, fg = pcall(function() return UIMgr:try_get_visible_ui('ui_finger_guide') end)
  if ok and fg then
    if fg.on_camera_swipe_end then
      pcall(fg.on_camera_swipe_end, fg, { mm_x = 0 })
    elseif fg.hide_ui_and_cell_drag_event then
      pcall(fg.hide_ui_and_cell_drag_event, fg)
    elseif fg.ui_hide then
      pcall(fg.ui_hide, fg)
    end
    CS.UnityEngine.Debug.Log('[BBHost-Guide] Completed ui_finger_guide via scroll wheel')
  end
end

local function _bb_guard_battle_setting(m)
  if type(m) ~= 'table' or m._bb_setting_guarded then return end
  m._bb_setting_guarded = true
  if m.ui_on_show then
    local orig_show = m.ui_on_show
    m.ui_on_show = function(self, ...)
      orig_show(self, ...)
      if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
      local ok, err = pcall(_bb_inject_action_cam_setting, self)
      if not ok then
        CS.UnityEngine.Debug.LogWarning('[BBHost-3DView] Settings inject err: ' .. tostring(err))
      end
      local okS, errS = pcall(_bb_inject_3d_sens_sliders, self)
      if not okS then
        CS.UnityEngine.Debug.LogWarning('[BBHost-3DView] Sens inject err: ' .. tostring(errS))
      end
      local ok2, err2 = pcall(_bb_inject_display_mode_setting, self)
      if not ok2 then
        CS.UnityEngine.Debug.LogWarning('[BBHost-Display] Inject err: ' .. tostring(err2))
      end
      local okG, errG = pcall(_bb_inject_pc_gfx_settings, self)
      if not okG then
        CS.UnityEngine.Debug.LogWarning('[BBHost-Gfx] Inject err: ' .. tostring(errG))
      end
    end
  end
  if m.ui_on_hide then
    local orig_hide = m.ui_on_hide
    m.ui_on_hide = function(self, ...)
      orig_hide(self, ...)
      if _G._bb_reapply_display_mode then pcall(_G._bb_reapply_display_mode) end
      if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
      if _G._bb_refresh_active_fight_hud then _G._bb_refresh_active_fight_hud() end
    end
  end
  for _, fnName in ipairs({'refresh', 'refresh_view', 'refresh_other_view', 'refresh_graphic_view', 'refresh_resolution_panle', 'refresh_gpg_page', 'BtnSave', 'RestLocalSettingInfo'}) do
    if type(m[fnName]) == 'function' then
      local orig_fn = m[fnName]
      m[fnName] = function(self, ...)
        local r = orig_fn(self, ...)
        if fnName == 'BtnSave' or fnName == 'refresh_resolution_panle' then
          if _G._bb_reapply_display_mode then pcall(_G._bb_reapply_display_mode) end
        end
        pcall(_bb_inject_action_cam_setting, self)
        pcall(_bb_inject_3d_sens_sliders, self)
        pcall(_bb_inject_display_mode_setting, self)
        pcall(_bb_inject_pc_gfx_settings, self)
        if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
        if _G._bb_refresh_active_fight_hud then _G._bb_refresh_active_fight_hud() end
        return r
      end
    end
  end
end
local _BB_PROLOGUE_SCENES = { ['Sc00_01_final'] = true }
_G._bb_is_prologue_active = function()
  local sname = ''
  local uname = ''
  pcall(function()
    if SceneMgr and SceneMgr.get_cur_scene_name then
      sname = tostring(SceneMgr:get_cur_scene_name() or '')
    end
    uname = tostring(CS.UnityEngine.SceneManagement.SceneManager.GetActiveScene().name or '')
  end)
  local sceneMatched = (_BB_PROLOGUE_SCENES[sname] == true) or (_BB_PROLOGUE_SCENES[uname] == true)
  local active = false
  local nodeId, roomId, episodeId, storyId = nil, nil, nil, nil
  local matchReason = 'default_non_prologue'
  if sceneMatched then
    pcall(function()
      if TowerMgr and TowerMgr.get_cur_node_id then nodeId = TowerMgr:get_cur_node_id() end
      local rm = TowerMgr and TowerMgr.get_cur_room and TowerMgr:get_cur_room()
      if rm then roomId = rm.v_room_id end
      if nodeId and ShareRes and ShareRes.get_chapter_node_cfg then
        local ncfg = ShareRes.get_chapter_node_cfg(nodeId)
        if type(ncfg) == 'table' then episodeId = ncfg.EpisodeId end
      end
      if StoryMgr and StoryMgr.v_cur_story_id then storyId = StoryMgr.v_cur_story_id end
    end)
    local nodeNum = tonumber(nodeId)
    local epNum = tonumber(episodeId)
    local roomNum = tonumber(roomId)
    local storyNum = tonumber(storyId)
    if nodeNum == 300018 or nodeNum == 300501 or epNum == 10030100 or roomNum == 10030100 or nodeNum == 10030100 then
      active = false
      matchReason = 'excluded_ch3_node'
    elseif roomNum == 1001 then
      active = true
      matchReason = 'room=1001'
    elseif storyNum == 100100011 or (storyNum ~= nil and storyNum >= 5000101 and storyNum <= 5000103) then
      active = true
      matchReason = 'story=' .. tostring(storyNum)
    elseif nodeNum ~= nil and nodeNum == 1 and (epNum == nil or epNum == 0) then
      active = true
      matchReason = 'node=1'
    elseif epNum ~= nil and epNum == 0 and nodeNum ~= nil and nodeNum > 0 and nodeNum < 100 then
      active = true
      matchReason = 'ep=0_node=' .. tostring(nodeNum)
    else
      active = false
      matchReason = 'not_confirmed_prologue'
    end
  end
  local logKey = sname .. '|' .. uname .. '|' .. tostring(active) .. '|' .. tostring(nodeId) .. '|' .. tostring(roomId) .. '|' .. tostring(episodeId)
  if logKey ~= '||false|nil|nil|nil' and _G._bb_last_prologue_scene ~= logKey then
    _G._bb_last_prologue_scene = logKey
    if sceneMatched then
      CS.UnityEngine.Debug.Log(string.format(
        '[BBHost-Prologue] %s check: active=%s reason=%s node=%s room=%s ep=%s story=%s',
        sname ~= '' and sname or uname, tostring(active), matchReason, tostring(nodeId), tostring(roomId), tostring(episodeId), tostring(storyId)))
    else
      CS.UnityEngine.Debug.Log(string.format('[BBHost-Prologue] scene=%s unity=%s active=%s', sname, uname, tostring(active)))
    end
  end
  if not active then
    if _G._bb_prologue_zoom ~= nil then _G._bb_prologue_zoom = nil end
    local cam = Global and Global.camera
    if cam and cam._bb_prologue_zoom_applied then
      cam._bb_prologue_zoom_applied = nil
      if not (_G._bb_is_3d_view_active and _G._bb_is_3d_view_active()) then
        cam.v_disable_camera_distance_correct = false
      end
    end
  end
  return active
end
_G._bb_is_scripted_camera_active = function()
  local cam = Global and Global.camera
  if not cam then
    if _G._bb_last_scripted_cam_active then
      _G._bb_last_scripted_cam_active = false
      CS.UnityEngine.Debug.Log('[BBHost-3DView] Scripted camera cleared (no_camera)')
    end
    return false
  end
  local cfgId = cam.v_camera_cfg_id
  local scId = cam.v_scene_camera_id
  local cfgNum = tonumber(cfgId)
  local scNum = tonumber(scId)
  local active = false
  if cfgNum == 1 and not (scNum and scNum > 1000) then
    cam._bb_scripted_scene_cam = false
    active = false
  elseif (cfgNum and cfgNum > 1000) or (scNum and scNum > 1000) or (cam._bb_scripted_scene_cam == true) then
    active = true
  end
  if _G._bb_last_scripted_cam_active ~= active then
    _G._bb_last_scripted_cam_active = active
    if active then
      CS.UnityEngine.Debug.Log(string.format(
        '[BBHost-3DView] Scripted camera active (cfg=%s, mode=%s, sceneCam=%s)',
        tostring(cfgId), tostring(cam.v_camera_mode), tostring(scId)))
    else
      cam._bb_tuned_cfg_id = nil
      CS.UnityEngine.Debug.Log(string.format(
        '[BBHost-3DView] Scripted camera cleared (cfg=%s, mode=%s, sceneCam=%s)',
        tostring(cfgId), tostring(cam.v_camera_mode), tostring(scId)))
    end
  end
  return active
end
_G._bb_is_3d_view_active = function()
  if CS.UnityEngine.PlayerPrefs.GetInt('BB_3DView', 0) ~= 1 then return false end
  if _G._bb_is_scripted_camera_active and _G._bb_is_scripted_camera_active() then return false end
  return true
end
local _BB_READER_OVERLAYS = {
  'collection_tip', 'collection_main', 'collect_bag_view',
  'archive_detail_pop', 'archive_detail_pop_new',
  'world_dic', 'world_dic_for_story',
  'egg_tips', 'info_tips',
  'desc_story',
  'fate_book_file', 'fate_book_file_preview', 'uifatebookfile',
  'ui_treasure_chest_handbook', 'ui_act_minesweeper_handbook',
}
_G._bb_get_visible_reader_overlay = function()
  if not UIMgr or not UIMgr.try_get_visible_ui then return nil end
  for _, name in ipairs(_BB_READER_OVERLAYS) do
    if UIMgr:try_get_visible_ui(name) then return name end
  end
  return nil
end
_G._bb_get_gameplay_block_reason = function()
  if not Global or not Global.gamemode or not Global.gamemode:gmode_is_game() then return 'not_in_game' end
  if SceneMgr and SceneMgr:check_main_scene() then return 'main_scene' end
  if not Global.camera then return 'no_camera' end
  if _G._bb_is_scripted_camera_active and _G._bb_is_scripted_camera_active() then return 'scripted_cam' end
  if TimeLineSeqPlayer and TimeLineSeqPlayer.IS_PLAY_TIMELINE then return 'timeline' end
  if StoryMgr and StoryMgr.is_playing_full_screen_story and StoryMgr:is_playing_full_screen_story() then return 'story' end
  if not UIMgr then return 'no_uimanager' end
  local cur_ui = UIMgr:get_cur_show_ui_name()
  if cur_ui ~= 'fight' then return 'ui=' .. tostring(cur_ui) end
  local overlays = {'ui_guide', 'graphic_guide_main', 'waiting', 'reconnecting', 'battle_setting', 'battle_setting_main', 'battle_bag4', 'ui_player_exit_tip', 'story', 'ui_timeline', 'ui_blackfade', 'ui_black_fade', 'black_fade'}
  for _, name in ipairs(overlays) do
    if UIMgr:try_get_visible_ui(name) then return 'overlay=' .. name end
  end
  local reader = _G._bb_get_visible_reader_overlay()
  if reader then
    if _G._bb_last_reader_overlay ~= reader then
      _G._bb_last_reader_overlay = reader
      if Global and Global.input_mgr and Global.input_mgr.release_all_input_key then
        pcall(Global.input_mgr.release_all_input_key, Global.input_mgr)
      end
      _G._bb_lua_mouse0_held = false
    end
    return 'overlay=' .. reader
  end
  _G._bb_last_reader_overlay = nil
  return ''
end
_G._bb_is_action_cam_gameplay = function()
  return _G._bb_get_gameplay_block_reason() == ''
end
_G._bb_is_free_view_gameplay = function()
  if _G._bb_get_gameplay_block_reason() ~= '' then return false end
  local cam = Global and Global.camera
  if not cam or not Config or not Config.CAMERA_VIEW_TYPE then return false end
  if _G._bb_is_3d_view_active and _G._bb_is_3d_view_active() then
    if cam.v_camera_mode ~= Config.CAMERA_VIEW_TYPE.SHOULDER then
      cam.v_camera_mode = Config.CAMERA_VIEW_TYPE.SHOULDER
    end
    if cam.v_allow_rotation ~= nil then cam.v_allow_rotation = true end
  end
  return cam.v_camera_mode == Config.CAMERA_VIEW_TYPE.SHOULDER
end
_G._bb_3d_zoom = CS.UnityEngine.PlayerPrefs.GetFloat('BB_3DZoom', 5.2)
if _G._bb_3d_zoom < 1.5 or _G._bb_3d_zoom > 12.0 then _G._bb_3d_zoom = 5.2 end
_G._bb_get_locked_prologue_zoom = function()
  if _G._bb_prologue_zoom == nil then
    _G._bb_prologue_zoom = _G._bb_3d_zoom or 5.2
  end
  return _G._bb_prologue_zoom
end
_G._bb_apply_cam_zoom = function(cam, z, snapCur)
  if not cam then return end
  cam.v_disable_camera_distance_correct = true
  if cam.stop_distance_correct then cam:stop_distance_correct() end
  if cam.v_pinch_distance ~= nil then cam.v_pinch_distance = z end
  if cam.v_cur_pinch_distance ~= nil then cam.v_cur_pinch_distance = z end
  if cam.v_target_distance ~= nil then cam.v_target_distance = z end
  if cam.v_target_val ~= nil then cam.v_target_val = z end
  if snapCur and cam.v_cur_distance ~= nil then cam.v_cur_distance = z end
  if cam.update_cache_camera_info then
    pcall(cam.update_cache_camera_info, cam, cam.v_camera_height, z)
  end
end
_G._bb_hook_camera_mod = function()
  local mod = package and package.loaded and (package.loaded['obj.camera'] or package.loaded['obj/camera'])
  if type(mod) ~= 'table' and Global and Global.camera then
    local mt = getmetatable(Global.camera)
    if type(mt) == 'table' then mod = type(mt.__index) == 'table' and mt.__index or mt end
  end
  if type(mod) == 'table' and not mod._bb_zoom_mod_hooked then
    mod._bb_zoom_mod_hooked = true
    if mod.move_correct_distance_on_shouldermode then
      local orig_mc = mod.move_correct_distance_on_shouldermode
      mod.move_correct_distance_on_shouldermode = function(self, ...)
        if Global and self == Global.camera and (_G._bb_is_prologue_active() or _G._bb_is_3d_view_active()) then
          if _G._bb_is_prologue_active() then
            local z = _G._bb_get_locked_prologue_zoom()
            self._bb_prologue_zoom_applied = true
            _G._bb_apply_cam_zoom(self, z, true)
          end
          return
        end
        return orig_mc(self, ...)
      end
    end
    if mod.init_camera_info then
      local orig_ici = mod.init_camera_info
      mod.init_camera_info = function(self, ...)
        local r = orig_ici(self, ...)
        if Global and self == Global.camera then
          if _G._bb_is_prologue_active() then
            self._bb_prologue_zoom_applied = true
            _G._bb_apply_cam_zoom(self, _G._bb_get_locked_prologue_zoom(), true)
          elseif _G._bb_is_3d_view_active() then
            _G._bb_apply_cam_zoom(self, _G._bb_3d_zoom or 5.2, true)
          end
        end
        return r
      end
    end
    if mod.set_camera_to_default_pos_in_shouldermode then
      local orig_scd = mod.set_camera_to_default_pos_in_shouldermode
      mod.set_camera_to_default_pos_in_shouldermode = function(self, ...)
        local r = orig_scd(self, ...)
        if Global and self == Global.camera then
          if _G._bb_is_prologue_active() then
            self._bb_prologue_zoom_applied = true
            _G._bb_apply_cam_zoom(self, _G._bb_get_locked_prologue_zoom(), true)
          elseif _G._bb_is_3d_view_active() then
            _G._bb_apply_cam_zoom(self, _G._bb_3d_zoom or 5.2, true)
          end
        end
        return r
      end
    end
    if mod.check_camera_collider then
      local orig_ccc = mod.check_camera_collider
      mod.check_camera_collider = function(self, hit_distance, ...)
        if Global and self == Global.camera and _G._bb_is_prologue_active() then
          local locked = _G._bb_get_locked_prologue_zoom()
          self._bb_prologue_zoom_applied = true
          self._bb_coll_hold = 0
          self._bb_colliding = false
          self.v_is_collider = false
          _G._bb_apply_cam_zoom(self, locked, true)
          return
        end
        if _G._bb_is_3d_view_active() and Global and self == Global.camera then
          local desired = _G._bb_3d_zoom or 5.2
          local dt = CS.UnityEngine.Time.unscaledDeltaTime or 0.016
          if dt < 0.0005 then dt = 0.0005 elseif dt > 0.05 then dt = 0.05 end
          self.v_disable_camera_distance_correct = true
          if self.stop_distance_correct then self:stop_distance_correct() end
          if type(hit_distance) == 'number' and hit_distance > 0 and hit_distance < (desired - 0.35) then
            local safeHit = math.max(0.85, hit_distance - 0.25)
            self._bb_coll_hold = 0.25
            self._bb_last_safe_hit = safeHit
            local curTgt = self.v_target_distance or desired
            if safeHit < curTgt then
              self.v_target_distance = safeHit
            else
              self.v_target_distance = curTgt + (safeHit - curTgt) * (1.0 - math.exp(-8.0 * dt))
            end
            self._bb_colliding = true
          else
            if (self._bb_coll_hold or 0) > 0 then
              self._bb_coll_hold = self._bb_coll_hold - dt
              self.v_target_distance = math.min(desired, self._bb_last_safe_hit or desired)
              self._bb_colliding = true
            else
              local curTgt = self.v_target_distance or desired
              if math.abs(desired - curTgt) < 0.02 then
                self.v_target_distance = desired
              else
                self.v_target_distance = curTgt + (desired - curTgt) * (1.0 - math.exp(-4.5 * dt))
              end
              self.v_target_val = desired
              self._bb_colliding = false
            end
          end
          self.v_is_collider = false
          return
        end
        return orig_ccc(self, hit_distance, ...)
      end
    end
    if mod._update_distance then
      local orig_ud = mod._update_distance
      mod._update_distance = function(self, ...)
        local usePro = _G._bb_is_prologue_active()
        local use3d = _G._bb_is_3d_view_active()
        if usePro and Global and self == Global.camera then
          local locked = _G._bb_get_locked_prologue_zoom()
          self._bb_prologue_zoom_applied = true
          self._bb_colliding = false
          self.v_is_collider = false
          _G._bb_apply_cam_zoom(self, locked, true)
          return locked
        end
        if use3d and Global and self == Global.camera then
          local dt = CS.UnityEngine.Time.unscaledDeltaTime or 0.016
          if dt < 0.0005 then dt = 0.0005 elseif dt > 0.05 then dt = 0.05 end
          local desired = _G._bb_3d_zoom or 5.2
          local cur = self.v_cur_distance or desired
          local tgt = self.v_target_distance or desired
          local speed = (tgt < cur) and (self._bb_colliding and 14.0 or 12.0) or 6.0
          local alpha = 1.0 - math.exp(-speed * dt)
          cur = cur + (tgt - cur) * alpha
          self.v_cur_distance = cur
          self.v_is_collider = false
          return cur
        end
        return orig_ud(self, ...)
      end
    end
    if mod._get_base_pos_in_shoulderMode then
      local orig_gbp = mod._get_base_pos_in_shoulderMode
      mod._get_base_pos_in_shoulderMode = function(self, ...)
        if self and self.v_camera_cfg and self.v_camera_cfg.DragParam == nil then
          self.v_camera_cfg.DragParam = { 0, 360, -89, 89 }
        end
        local ok, r1, r2, r3 = pcall(orig_gbp, self, ...)
        if ok then return r1, r2, r3 end
        return 0, 0, 0
      end
    end
    if mod.set_camera_id and not mod._bb_mod_set_cam_hooked then
      mod._bb_mod_set_cam_hooked = true
      local orig_msci = mod.set_camera_id
      mod.set_camera_id = function(self, cam_id, ...)
        if Global and self == Global.camera then
          local idNum = tonumber(cam_id)
          if cam_id == nil or (idNum and idNum <= 1000) then
            self._bb_scripted_scene_cam = false
          end
          _G._bb_cam_transition_pending = true
        end
        return orig_msci(self, cam_id, ...)
      end
    end
    if mod.set_scene_camera and not mod._bb_mod_set_sc_hooked then
      mod._bb_mod_set_sc_hooked = true
      local orig_mssc = mod.set_scene_camera
      mod.set_scene_camera = function(self, cam_id, ...)
        if Global and self == Global.camera then
          local idNum = tonumber(cam_id)
          self._bb_scripted_scene_cam = (idNum ~= nil and idNum > 1000)
          _G._bb_cam_transition_pending = true
        end
        return orig_mssc(self, cam_id, ...)
      end
    end
    CS.UnityEngine.Debug.Log('[BBHost-3DView] Hooked obj.camera smooth zoom & ground collision')
  end
end
_G._bb_set_3d_zoom = function(z)
  _G._bb_hook_camera_mod()
  if _G._bb_is_prologue_active and _G._bb_is_prologue_active() then
    local locked = _G._bb_get_locked_prologue_zoom()
    if Global and Global.camera then
      Global.camera._bb_prologue_zoom_applied = true
      _G._bb_apply_cam_zoom(Global.camera, locked, true)
    end
    return
  end
  _G._bb_3d_zoom = z
  if Global and Global.camera then
    _G._bb_apply_cam_zoom(Global.camera, z, false)
  end
end
_G._bb_set_prologue_zoom = function(z)
  if not (_G._bb_is_prologue_active and _G._bb_is_prologue_active()) then
    _G._bb_prologue_zoom = nil
    return
  end
  _G._bb_prologue_zoom = z
  _G._bb_hook_camera_mod()
  if Global and Global.camera then
    Global.camera._bb_prologue_zoom_applied = true
    _G._bb_apply_cam_zoom(Global.camera, z, false)
  end
end
_G._bb_pan_camera = function(dx, dy, forceTune)
  if not Global or not Global.camera then return end
  _G._bb_hook_camera_mod()
  if _G._bb_is_scripted_camera_active and _G._bb_is_scripted_camera_active() then return end
  if TimeLineSeqPlayer and TimeLineSeqPlayer.IS_PLAY_TIMELINE then return end
  local cam = Global.camera
  local cfgId = cam.v_camera_cfg_id
  local curRoomId = nil
  pcall(function()
    local rm = TowerMgr and TowerMgr.get_cur_room and TowerMgr:get_cur_room()
    if rm then curRoomId = rm.v_room_id end
  end)
  local modeChanged = Config and Config.CAMERA_VIEW_TYPE and cam.v_camera_mode ~= Config.CAMERA_VIEW_TYPE.SHOULDER
  if modeChanged then
    cam.v_camera_mode = Config.CAMERA_VIEW_TYPE.SHOULDER
  end
  local inPrologue = _G._bb_is_prologue_active and _G._bb_is_prologue_active() or false
  if not cam._bb_3d_tuned then
    cam._bb_3d_tuned = true
    cam._bb_tuned_cfg_id = cfgId
    cam._bb_tuned_room_id = curRoomId
    if cam.v_min_angle_x then cam.v_min_angle_x = math.min(cam.v_min_angle_x, -25) end
    if cam.v_max_angle_x then cam.v_max_angle_x = math.max(cam.v_max_angle_x, 55) end
    if cam.v_target_euler then
      cam.v_target_euler.x = 18
      if cam._clamp_euler then pcall(cam._clamp_euler, cam, cam.v_target_euler) end
    end
    local z = inPrologue and _G._bb_get_locked_prologue_zoom() or (_G._bb_3d_zoom or 5.2)
    if inPrologue then cam._bb_prologue_zoom_applied = true end
    _G._bb_apply_cam_zoom(cam, z, true)
    CS.UnityEngine.Debug.Log('[BBHost-3DView] Engaged 3D View camera tuning')
  elseif forceTune or cam._bb_tuned_cfg_id ~= cfgId or cam._bb_tuned_room_id ~= curRoomId or modeChanged then
    cam._bb_tuned_cfg_id = cfgId
    cam._bb_tuned_room_id = curRoomId
    if cam.v_min_angle_x then cam.v_min_angle_x = math.min(cam.v_min_angle_x, -25) end
    if cam.v_max_angle_x then cam.v_max_angle_x = math.max(cam.v_max_angle_x, 55) end
    local z = inPrologue and _G._bb_get_locked_prologue_zoom() or (_G._bb_3d_zoom or 5.2)
    if inPrologue then cam._bb_prologue_zoom_applied = true end
    _G._bb_apply_cam_zoom(cam, z, inPrologue)
    CS.UnityEngine.Debug.Log(string.format('[BBHost-3DView] Re-applied 3D View camera tuning after transition (cfg=%s, room=%s)', tostring(cfgId), tostring(curRoomId)))
  end
  if cam.v_allow_rotation ~= nil then cam.v_allow_rotation = true end
  if cam.v_swipe_rotation_x ~= nil and cam.v_swipe_rotation_x == 0 then cam.v_swipe_rotation_x = 0.25 end
  if cam.v_swipe_rotation_y ~= nil and cam.v_swipe_rotation_y == 0 then cam.v_swipe_rotation_y = 0.25 end
  cam.v_need_fix_rotation = false
  if cam.v_swipe_protect_time ~= nil then cam.v_swipe_protect_time = 0.5 end
  if cam.v_stop_correct_time ~= nil then cam.v_stop_correct_time = 0.5 end
  if (dx ~= 0 or dy ~= 0) and cam.on_touch_swipe then
    cam:on_touch_swipe(dx, dy)
  end
end
_G._bb_pan_free_view = function(dx, dy)
  if not Global or not Global.camera then return end
  local cam = Global.camera
  if not Config or not Config.CAMERA_VIEW_TYPE or cam.v_camera_mode ~= Config.CAMERA_VIEW_TYPE.SHOULDER then return end
  cam.v_need_fix_rotation = false
  if cam.v_swipe_protect_time ~= nil then cam.v_swipe_protect_time = 0.5 end
  if cam.v_stop_correct_time ~= nil then cam.v_stop_correct_time = 0.5 end
  if (dx ~= 0 or dy ~= 0) and cam.on_touch_swipe then
    cam:on_touch_swipe(dx, dy)
  end
end
_G._bb_pan_camera_end = function()
  if Global and Global.camera and Global.camera.on_touch_swipe_end then
    Global.camera:on_touch_swipe_end()
  end
end
_G._bb_check_camera_transition = function()
  if _G._bb_get_gameplay_block_reason and _G._bb_get_gameplay_block_reason() ~= '' then return false end
  if _G._bb_is_scripted_camera_active and _G._bb_is_scripted_camera_active() then return false end
  if not Global or not Global.camera then return false end
  _G._bb_hook_camera_mod()
  local cam = Global.camera
  local triggered = false
  if _G._bb_last_cam_ref ~= cam then
    _G._bb_last_cam_ref = cam
    triggered = true
    if cam.set_camera_id and not cam._bb_set_cam_hooked then
      cam._bb_set_cam_hooked = true
      local orig_sci = cam.set_camera_id
      cam.set_camera_id = function(self, ...)
        _G._bb_cam_transition_pending = true
        return orig_sci(self, ...)
      end
    end
    if cam.set_scene_camera and not cam._bb_set_sc_hooked then
      cam._bb_set_sc_hooked = true
      local orig_ssc = cam.set_scene_camera
      cam.set_scene_camera = function(self, ...)
        _G._bb_cam_transition_pending = true
        return orig_ssc(self, ...)
      end
    end
  end
  if _G._bb_cam_transition_pending then
    _G._bb_cam_transition_pending = false
    triggered = true
  end
  local fadeVis = UIMgr and ((UIMgr.try_get_visible_ui and (UIMgr:try_get_visible_ui('ui_black_fade') or UIMgr:try_get_visible_ui('black_fade'))) ~= nil)
  if fadeVis then
    _G._bb_was_fade_vis = true
  elseif _G._bb_was_fade_vis then
    _G._bb_was_fade_vis = false
    triggered = true
  end
  if Config and Config.CAMERA_VIEW_TYPE and cam.v_camera_mode ~= Config.CAMERA_VIEW_TYPE.SHOULDER then
    triggered = true
  end
  if cam.v_allow_rotation == false then
    triggered = true
  end
  if cam._bb_tuned_cfg_id ~= cam.v_camera_cfg_id then
    cam._bb_tuned_cfg_id = cam.v_camera_cfg_id
    if cam.v_min_angle_x then cam.v_min_angle_x = math.min(cam.v_min_angle_x, -25) end
    if cam.v_max_angle_x then cam.v_max_angle_x = math.max(cam.v_max_angle_x, 55) end
    _G._bb_apply_cam_zoom(cam, _G._bb_3d_zoom or 5.2, false)
  end
  return triggered
end
_G._bb_cam_diag_str = function()
  if not Global or not Global.camera then return 'no_cam' end
  local cam = Global.camera
  return string.format('mode=%s allowRot=%s cfg=%s pinch=%s',
    tostring(cam.v_camera_mode), tostring(cam.v_allow_rotation),
    tostring(cam.v_camera_cfg_id), tostring(cam.v_pinch_distance))
end
_G._bb_skill_aim_state = { active = false, code = nil, mode = nil, dirX = 0, dirZ = 1 }
_G._bb_update_skill_aim = function(isLocked, mouseX, mouseY, deltaX, deltaY)
  local st = _G._bb_skill_aim_state
  local ind = package and package.loaded and (package.loaded['uimodule.fight.skill_indicator'] or package.loaded['uimodule/fight/skill_indicator'])
  if type(ind) ~= 'table' or type(ind.get_key) ~= 'function' or type(ind.set_cur_pos) ~= 'function' then
    if st.active then
      st.active = false
      CS.UnityEngine.Debug.Log('[BBHost-SkillAim] Released (code=' .. tostring(st.code) .. ')')
      st.code = nil
      st.mode = nil
    end
    return
  end
  local activeCode, activeKey = nil, nil
  for code = 1, 40 do
    local ok, k = pcall(ind.get_key, code)
    if ok and type(k) == 'table' and k.v_enable == true and k.joy_stick_r ~= nil and k.joy_stick_r > 0 then
      activeCode = code
      activeKey = k
      break
    end
  end
  if not activeCode or not Global or not Global.hero or not Global.hero.get_pos_vec3 then
    if st.active then
      st.active = false
      CS.UnityEngine.Debug.Log('[BBHost-SkillAim] Released (code=' .. tostring(st.code) .. ')')
      st.code = nil
      st.mode = nil
    end
    return
  end
  local camObj = CS.UnityEngine.Camera.main
  if not camObj and Global.camera and Global.camera.v_camera then camObj = Global.camera.v_camera end
  if not camObj then return end
  local hpos = Global.hero:get_pos_vec3()
  if not hpos then return end
  local modeName = isLocked and 'locked' or 'unlocked'
  if isLocked and _G._bb_is_scripted_camera_active and _G._bb_is_scripted_camera_active() then
    isLocked = false
    modeName = 'unlocked'
  end
  local wx, wz = nil, nil
  local range = 8.0
  if activeKey.area and type(activeKey.area.sizex) == 'number' and activeKey.area.sizex > 0 then
    range = activeKey.area.sizex * 0.5
  end
  if isLocked then
    if (not st.active) or st.code ~= activeCode or st.mode ~= modeName then
      local fwd = camObj.transform.forward
      local flen = math.sqrt(fwd.x * fwd.x + fwd.z * fwd.z)
      if flen > 0.001 then
        st.dirX = fwd.x / flen
        st.dirZ = fwd.z / flen
      else
        st.dirX = 0
        st.dirZ = 1
      end
    elseif math.abs(deltaX or 0) > 0.0001 or math.abs(deltaY or 0) > 0.0001 then
      local yaw = (deltaX or 0) * 0.025
      local c = math.cos(yaw)
      local s = math.sin(yaw)
      local nx = st.dirX * c + st.dirZ * s
      local nz = -st.dirX * s + st.dirZ * c
      local nlen = math.sqrt(nx * nx + nz * nz)
      if nlen > 0.001 then
        st.dirX = nx / nlen
        st.dirZ = nz / nlen
      end
    end
    wx = hpos.x + st.dirX * range
    wz = hpos.z + st.dirZ * range
  else
    local ray = camObj:ScreenPointToRay(CS.UnityEngine.Vector3(mouseX, mouseY, 0))
    local dy = ray.direction.y
    if math.abs(dy) > 0.0001 then
      local t = (hpos.y - ray.origin.y) / dy
      if t > 0 and t < 500 then
        wx = ray.origin.x + ray.direction.x * t
        wz = ray.origin.z + ray.direction.z * t
      end
    end
  end
  if wx == nil or wz == nil then return end
  if (not st.active) or st.code ~= activeCode or st.mode ~= modeName then
    st.active = true
    st.code = activeCode
    st.mode = modeName
    CS.UnityEngine.Debug.Log(string.format('[BBHost-SkillAim] Engaged (code=%s, mode=%s)', tostring(activeCode), modeName))
  end
  if ind.can_drag_state_map then ind.can_drag_state_map[activeCode] = true end
  pcall(ind.set_cur_pos, activeCode, wx, wz)
end
_G._bb_cutscene_exit_diag = function()
  local cur_ui = UIMgr and UIMgr.get_cur_show_ui_name and UIMgr:get_cur_show_ui_name() or 'nil'
  local vis = {}
  local check_uis = {'fight', 'story', 'ui_timeline', 'ui_blackfade', 'uistory'}
  if UIMgr and UIMgr.try_get_visible_ui then
    for _, n in ipairs(check_uis) do
      local ok, u = pcall(function() return UIMgr:try_get_visible_ui(n) end)
      if ok and u then
        local a = ''
        pcall(function()
          if u.v_black_canvas_grp then a = string.format('(alpha=%.2f)', u.v_black_canvas_grp.alpha)
          elseif u.v_object then
            local cg = u.v_object:GetComponent('CanvasGroup')
            if cg then a = string.format('(alpha=%.2f)', cg.alpha) end
          end
          if n == 'uistory' and u.v_uiobjects then
            local dbg = u.v_uiobjects.DestroyBg
            local bbg = u.v_uiobjects.BlackBg
            local eb = u.v_uiobjects.ExtraBgMask
            a = a .. string.format('[dbg=%s,bbg=%s,eb=%s]',
              tostring(dbg and dbg.activeInHierarchy),
              tostring(bbg and bbg.activeInHierarchy),
              tostring(eb and eb.activeInHierarchy))
          end
        end)
        table.insert(vis, n .. a)
      end
    end
  end
  local dis_cnt = UIMgr and UIMgr.v_disable_camera_count or -1
  local wcam_act = 'nil'
  pcall(function()
    if UIMgr and UIMgr.get_world_camera_obj then
      local w = UIMgr:get_world_camera_obj()
      if w then wcam_act = tostring(w.activeInHierarchy) end
    end
  end)
  local gcam = 'nil'
  if Global and Global.camera then
    local c = Global.camera
    local obj_act = c.v_camera_obj and tostring(c.v_camera_obj.activeInHierarchy) or 'nil'
    local cam_en = c.v_camera and tostring(c.v_camera.enabled) or 'nil'
    gcam = string.format('objAct=%s camEn=%s mode=%s', obj_act, cam_en, tostring(c.v_camera_mode))
  end
  local st = StoryMgr and StoryMgr.is_playing_story and tostring(StoryMgr:is_playing_story()) or 'nil'
  local tl = TimeLineSeqPlayer and tostring(TimeLineSeqPlayer.IS_PLAY_TIMELINE) or 'nil'
  local fs_lost = SceneMgr and tostring(SceneMgr.v_fs_connect_lost) or 'nil'
  local vid = VideoMgr and tostring(VideoMgr.v_playing) or 'nil'
  local dfe = (Global and Global.scene_mgr and Global.scene_mgr.v_scene_logic and Global.scene_mgr.v_scene_logic.v_delay_fight_end_data ~= nil) and 'true' or 'false'
  return string.format('cur_ui=%s vis=[%s] disCam=%s wcamAct=%s gcam={%s} story=%s tl=%s fsLost=%s vid=%s delayFightEnd=%s',
    tostring(cur_ui), table.concat(vis, ','), tostring(dis_cnt), wcam_act, gcam, st, tl, fs_lost, vid, dfe)
end
_G._bb_check_post_cutscene_stuck = function()
  if not UIMgr or not UIMgr.get_cur_show_ui_name then return '' end
  if UIMgr:get_cur_show_ui_name() ~= 'fight' then return '' end
  if StoryMgr and StoryMgr.is_playing_story and StoryMgr:is_playing_story() then return '' end
  if TimeLineSeqPlayer and TimeLineSeqPlayer.IS_PLAY_TIMELINE then return '' end
  local fixes = {}
  if UIMgr.try_get_visible_ui then
    local ok, bf = pcall(function() return UIMgr:try_get_visible_ui('ui_blackfade') end)
    if ok and bf then
      local alpha = 1
      pcall(function() if bf.v_black_canvas_grp then alpha = bf.v_black_canvas_grp.alpha end end)
      if alpha > 0.05 then
        pcall(function() bf:ui_hide() end)
        table.insert(fixes, string.format('hid_ui_blackfade(alpha=%.2f)', alpha))
      end
    end
    local ok_us, us = pcall(function() return UIMgr:try_get_visible_ui('uistory') end)
    if ok_us and us then
      local alpha = 1
      pcall(function()
        if us.v_object then
          local cg = us.v_object:GetComponent('CanvasGroup')
          if cg then alpha = cg.alpha end
        end
      end)
      local vis_flag = true
      pcall(function() if us.visible then vis_flag = us:visible() end end)
      if vis_flag or alpha > 0.05 then
        pcall(function()
          if us.v_uiobjects and us.v_uiobjects.DestroyBg then
            us.v_uiobjects.DestroyBg:SetActiveEx(false)
          end
          us:ui_hide()
        end)
        table.insert(fixes, string.format('hid_uistory(alpha=%.2f)', alpha))
      end
    end
    local ok_tl, utl = pcall(function() return UIMgr:try_get_visible_ui('ui_timeline') end)
    if ok_tl and utl then
      pcall(function() utl:ui_hide() end)
      table.insert(fixes, 'hid_ui_timeline')
    end
  end
  if UIMgr.v_disable_camera_count and UIMgr.v_disable_camera_count > 0 then
    table.insert(fixes, 'reset_disable_camera_count=' .. tostring(UIMgr.v_disable_camera_count))
    UIMgr.v_disable_camera_count = 0
    if UIMgr.check_enable_camera then pcall(function() UIMgr:check_enable_camera() end) end
  end
  pcall(function()
    if UIMgr.get_world_camera_obj then
      local w = UIMgr:get_world_camera_obj()
      if w and not w.activeInHierarchy then
        w:SetActive(true)
        table.insert(fixes, 'activated_world_camera_obj')
      end
    end
  end)
  if Global and Global.camera then
    local c = Global.camera
    local need = false
    pcall(function()
      if (c.v_camera_obj and not c.v_camera_obj.activeInHierarchy) or (c.v_camera and not c.v_camera.enabled) then
        need = true
      end
    end)
    if need then
      pcall(function() if c.set_active then c:set_active(true) end end)
      pcall(function() if c.set_enable_camera then c:set_enable_camera(true) end end)
      table.insert(fixes, 'restored_Global_camera')
    end
  end
  return table.concat(fixes, ', ')
end

-- === 3D View Combat HUD, Joystick Hide & MB1 Basic Attack ===
local function _bb_to_key_int(k)
  if type(k) == 'number' then return k end
  if k == nil then return -1 end
  local ok, n = pcall(function() return CS.System.Convert.ToInt32(k) end)
  if ok and type(n) == 'number' then return n end
  local s = tostring(k)
  if string.find(s, 'Mouse0') then return 323 end
  if string.find(s, 'Space') then return 32 end
  return -1
end

local function _bb_get_basic_attack_key()
  local k = CS.UnityEngine.KeyCode.Space
  if BattleSettingMgr and BattleSettingMgr.v_local_setting_info and BattleSettingMgr.v_local_setting_info.button_basic_attack then
    k = BattleSettingMgr.v_local_setting_info.button_basic_attack
  end
  if BattleSettingMgr and BattleSettingMgr.get_keycode_inputcode_map then
    local ok, map = pcall(function() return BattleSettingMgr:get_keycode_inputcode_map() end)
    if ok and map then
      if not map[k] and type(k) == 'userdata' then
        local ok2, ik = pcall(function() return CS.System.Convert.ToInt32(k) end)
        if ok2 and ik and map[ik] then k = ik end
      end
      if not map[k] then
        if map[CS.UnityEngine.KeyCode.Space] then k = CS.UnityEngine.KeyCode.Space
        elseif map[32] then k = 32 end
      end
    end
  end
  return k
end

local function _bb_is_mouse0_key(keycode)
  if keycode == 323 or keycode == CS.UnityEngine.KeyCode.Mouse0 then return true end
  local s = tostring(keycode)
  return s == '323' or string.find(s, 'Mouse0') ~= nil
end

_G._bb_is_mouse0_attack_allowed = function()
  if not (_G._bb_is_3d_view_active and _G._bb_is_3d_view_active()) then return true end
  if not _G._bb_is_action_cam_gameplay() then return false end
  return CS.UnityEngine.Cursor.lockState == CS.UnityEngine.CursorLockMode.Locked
end

local _bb_syncing_keybind = false
local function _bb_apply_basic_attack_key(targetInt, reason)
  if not BattleSettingMgr then return end
  local info = BattleSettingMgr.v_local_setting_info or (BattleSettingMgr.get_local_setting_info and BattleSettingMgr:get_local_setting_info())
  if not info then return end
  local curVal = info.button_basic_attack
  local curInt = _bb_to_key_int(curVal)
  if curInt == targetInt then return end
  local newVal = targetInt
  if type(curVal) ~= 'number' then
    if targetInt == 323 then
      newVal = CS.UnityEngine.KeyCode.Mouse0
    elseif targetInt == 32 then
      newVal = CS.UnityEngine.KeyCode.Space
    else
      local ok, enumVal = pcall(function() return CS.UnityEngine.KeyCode.__CastFrom(targetInt) end)
      if ok and enumVal then newVal = enumVal end
    end
  end
  _bb_syncing_keybind = true
  info.button_basic_attack = newVal
  if BattleSettingMgr.v_pre_local_setting_info then
    BattleSettingMgr.v_pre_local_setting_info.button_basic_attack = newVal
  end
  if BattleSettingMgr._update_input_setting then pcall(function() BattleSettingMgr:_update_input_setting() end) end
  if BattleSettingMgr._update_input_map then pcall(function() BattleSettingMgr:_update_input_map() end) end
  if BattleSettingMgr.save_keyboard_setting then pcall(function() BattleSettingMgr:save_keyboard_setting() end) end
  if BattleSettingMgr.save_local_setting_info then pcall(function() BattleSettingMgr:save_local_setting_info() end) end
  if MsgGame and Const and Const.MSG_UPDATE_INPUT_SETTING then
    pcall(function() MsgGame:mq_publish2(Const.MSG_UPDATE_INPUT_SETTING) end)
  end
  _bb_syncing_keybind = false
  CS.UnityEngine.Debug.Log(string.format('[BBHost-HUD] BasicAttack keybind: %d -> %d (%s)', curInt, targetInt, tostring(reason)))
end

_G._bb_sync_basic_attack_keybind = function()
  if _bb_syncing_keybind or not BattleSettingMgr then return end
  local info = BattleSettingMgr.v_local_setting_info or (BattleSettingMgr.get_local_setting_info and BattleSettingMgr:get_local_setting_info())
  if not info then return end
  local is3d = (_G._bb_is_3d_view_active and _G._bb_is_3d_view_active()) or false
  if is3d then
    local saved = CS.UnityEngine.PlayerPrefs.GetInt('BB_SavedBasicAttackKey', -1)
    if saved < 0 then
      local curInt = _bb_to_key_int(info.button_basic_attack)
      if curInt == 323 then curInt = 32 end
      CS.UnityEngine.PlayerPrefs.SetInt('BB_SavedBasicAttackKey', curInt)
      CS.UnityEngine.PlayerPrefs.Save()
    end
    _bb_apply_basic_attack_key(323, '3D View')
  else
    local saved = CS.UnityEngine.PlayerPrefs.GetInt('BB_SavedBasicAttackKey', -1)
    if saved > 0 and saved ~= 323 then
      _bb_apply_basic_attack_key(saved, 'Restore non-3D')
      CS.UnityEngine.PlayerPrefs.SetInt('BB_SavedBasicAttackKey', -1)
      CS.UnityEngine.PlayerPrefs.Save()
    end
  end
end

_G._bb_handle_stage_escape = function()
  if not Global or not Global.gamemode or not Global.gamemode:gmode_is_game() then return false end
  if SceneMgr and SceneMgr:check_main_scene() then return false end
  if not UIMgr then return false end
  local reader = _G._bb_get_visible_reader_overlay and _G._bb_get_visible_reader_overlay()
  if reader then
    local rui = UIMgr:try_get_visible_ui(reader)
    if rui and rui.ui_hide then
      pcall(function() rui:ui_hide() end)
    elseif UIMgr.try_hide_ui then
      pcall(function() UIMgr:try_hide_ui(reader) end)
    end
    CS.UnityEngine.Debug.Log('[BBHost-Escape] Closed reader overlay: ' .. reader)
    return true
  end
  local closeOrder = {'ui_player_exit_tip', 'battle_setting', 'battle_setting_main', 'graphic_guide_main', 'ui_guide', 'battle_bag4'}
  for _, name in ipairs(closeOrder) do
    local ui = UIMgr:try_get_visible_ui(name)
    if ui then
      if ui.ui_hide then
        pcall(function() ui:ui_hide() end)
      elseif UIMgr.try_hide_ui then
        pcall(function() UIMgr:try_hide_ui(name) end)
      end
      CS.UnityEngine.Debug.Log('[BBHost-Escape] Closed stage menu: ' .. name)
      return true
    end
  end
  local cur_ui = UIMgr:get_cur_show_ui_name()
  if cur_ui == 'fight' then
    local fui = UIMgr:try_get_visible_ui('fight')
    local clicked = false
    if fui and fui.v_uiobjects then
      local btnGo = fui.v_uiobjects.Button_Pause or fui.v_uiobjects.Pause
      if btnGo then
        local btn = btnGo:GetComponent(typeof(CS.UnityEngine.UI.Button))
        if btn and btn.onClick then
          pcall(function() btn.onClick:Invoke() end)
          clicked = true
        end
      end
    end
    if not clicked and UIMgr.get_ui then
      local bag = UIMgr:get_ui('battle_bag4')
      if bag and bag.ui_show then pcall(function() bag:ui_show() end) end
    end
    CS.UnityEngine.Debug.Log('[BBHost-Escape] Opened in-stage Pause Menu (battle_bag4)')
    return true
  end
  return false
end

_G._bb_lua_mouse0_held = false
local _bb_key_diag_count = 0
local function _bb_guard_input_mgr(m)
  if type(m) ~= 'table' or m._bb_input_guarded then return end
  m._bb_input_guarded = true
  if m.on_click_escape then
    m._bb_orig_on_click_escape = m.on_click_escape
    m.on_click_escape = function(self, ...)
      if _G._bb_escape_for_rebind_prompt and _G._bb_escape_for_rebind_prompt() then
        return true
      end
      if _G._bb_handle_stage_escape and _G._bb_handle_stage_escape() then
        return
      end
      return m._bb_orig_on_click_escape(self, ...)
    end
  end
  if m.on_key then
    m._bb_orig_on_key = m.on_key
    m.on_key = function(self, keycode, ...)
      local kInt = _bb_to_key_int(keycode)
      if _G._bb_get_visible_reader_overlay and _G._bb_get_visible_reader_overlay() and kInt ~= 27 then
        return
      end
      if _G._bb_is_3d_view_active and _G._bb_is_3d_view_active() then
        local allowed = _G._bb_is_mouse0_attack_allowed()
        if _bb_key_diag_count < 10 and (kInt == 323 or kInt == 113 or kInt == 101 or kInt == 114 or kInt == 118 or kInt == 304 or kInt == 32) then
          _bb_key_diag_count = _bb_key_diag_count + 1
          CS.UnityEngine.Debug.Log(string.format('[BBHost-KeyDiag] on_key(%s, int=%d) allowed=%s lock=%s',
            tostring(keycode), kInt, tostring(allowed), tostring(CS.UnityEngine.Cursor.lockState)))
        end
        if _bb_is_mouse0_key(keycode) then
          if not allowed then return end
          _G._bb_lua_mouse0_held = true
        elseif _G._bb_is_action_cam_gameplay() and kInt == 32 then
          return
        end
      end
      return m._bb_orig_on_key(self, keycode, ...)
    end
  end
  if m.on_key_up then
    m._bb_orig_on_key_up = m.on_key_up
    m.on_key_up = function(self, keycode, ...)
      local kInt = _bb_to_key_int(keycode)
      if kInt == 27 and _G._bb_handle_stage_escape and _G._bb_handle_stage_escape() then
        return
      end
      if _G._bb_is_3d_view_active and _G._bb_is_3d_view_active() then
        if _bb_is_mouse0_key(keycode) then
          _G._bb_lua_mouse0_held = false
        elseif _G._bb_is_action_cam_gameplay() and kInt == 32 then
          return
        end
      end
      return m._bb_orig_on_key_up(self, keycode, ...)
    end
  end
  CS.UnityEngine.Debug.Log('[BBHost-HUD] Guarded InputMgr (3D View MB1 safety gate + stage Escape)')
end

_G._bb_basic_attack_down = function()
  if _G._bb_lua_mouse0_held then return end
  local im = (Global and Global.input_mgr) or (package and package.loaded and package.loaded['manager.input.input_mgr'])
  if not im then return end
  if not im._bb_input_guarded then _bb_guard_input_mgr(im) end
  _G._bb_lua_mouse0_held = true
  local atkKey = _bb_get_basic_attack_key()
  if _bb_key_diag_count < 10 then
    _bb_key_diag_count = _bb_key_diag_count + 1
    CS.UnityEngine.Debug.Log(string.format('[BBHost-KeyDiag] MB1 down -> orig_on_key(%s, int=%d)', tostring(atkKey), _bb_to_key_int(atkKey)))
  end
  local fn = im._bb_orig_on_key or im.on_key
  if fn then fn(im, atkKey) end
end

_G._bb_basic_attack_up = function()
  if not _G._bb_lua_mouse0_held then return end
  _G._bb_lua_mouse0_held = false
  local im = (Global and Global.input_mgr) or (package and package.loaded and package.loaded['manager.input.input_mgr'])
  if not im then return end
  if not im._bb_input_guarded then _bb_guard_input_mgr(im) end
  local fn = im._bb_orig_on_key_up or im.on_key_up
  if fn then fn(im, _bb_get_basic_attack_key()) end
end

local function _bb_find_pctouch_info(btnGo)
  if not btnGo then return nil, nil, nil end
  local tr = btnGo.transform
  local pct = nil
  for i = 0, tr.childCount - 1 do
    local c = tr:GetChild(i)
    if string.sub(c.name, 1, 7) == 'PCTouch' then
      pct = c
      break
    end
  end
  if not pct then return nil, nil, nil end
  local bg = pct:Find('TouchBg')
  local txtTr = bg and bg:Find('TouchText') or pct:Find('TouchText')
  local txtComp = nil
  if txtTr then
    if CS.TMPro and CS.TMPro.TMP_Text then txtComp = txtTr:GetComponent(typeof(CS.TMPro.TMP_Text)) end
    if not txtComp then txtComp = txtTr:GetComponent(typeof(CS.UnityEngine.UI.Text)) end
  end
  return pct, bg, txtComp
end

local function _bb_apply_fight_hud(ui_obj)
  if not ui_obj or not ui_obj.v_uiobjects then return end
  local is3d = (CS.UnityEngine.PlayerPrefs.GetInt('BB_3DView', 0) == 1)

  -- 1. Hide/Restore Left-Side Mobile Virtual Joystick without disabling WASD
  local pj = ui_obj.v_uiobjects.PanelJoystick
  if not pj and ui_obj.v_object then
    local t = ui_obj.v_object.transform:Find('SafeArea/JoystickContent_/PanelJoystick_')
    if t then pj = t.gameObject end
  end
  if pj then
    local cg = pj:GetComponent(typeof(CS.UnityEngine.CanvasGroup))
    if not ui_obj._bb_joy_cached then
      ui_obj._bb_joy_cached = true
      if cg then
        ui_obj._bb_joy_orig = { had = true, alpha = cg.alpha, interactable = cg.interactable, blocks = cg.blocksRaycasts }
      else
        ui_obj._bb_joy_orig = { had = false, alpha = 1, interactable = true, blocks = true }
      end
    end
    if is3d then
      if not cg then cg = pj:AddComponent(typeof(CS.UnityEngine.CanvasGroup)) end
      cg.alpha = 0
      cg.interactable = false
      cg.blocksRaycasts = false
    else
      if cg and ui_obj._bb_joy_orig then
        cg.alpha = ui_obj._bb_joy_orig.alpha
        cg.interactable = ui_obj._bb_joy_orig.interactable
        cg.blocksRaycasts = ui_obj._bb_joy_orig.blocks
      end
    end
  end

  -- 2. Diagnostic dump + Cache original transforms of bottom-right skill buttons (never overwrite if 3D View is already applied)
  local btnNames = { 'Btn_skill3', 'Btn_skill1', 'Btn_skill8', 'Btn_skill4', 'Btn_skill5', 'Btn_skill7', 'Btn_skill2' }
  if not ui_obj._bb_hud_orig and not ui_obj._bb_hud_applied_3d then
    ui_obj._bb_hud_orig = {}
    local diag = {}
    for _, bname in ipairs(btnNames) do
      local go = ui_obj.v_uiobjects[bname]
      if go then
        local rt = go:GetComponent(typeof(CS.UnityEngine.RectTransform))
        local pct, bg, txtComp = _bb_find_pctouch_info(go)
        local pctRt = pct and pct:GetComponent(typeof(CS.UnityEngine.RectTransform)) or nil
        local bgRt = bg and bg:GetComponent(typeof(CS.UnityEngine.RectTransform)) or nil
        ui_obj._bb_hud_orig[bname] = {
          amin = rt.anchorMin, amax = rt.anchorMax, pivot = rt.pivot,
          apos = rt.anchoredPosition, scale = rt.localScale,
          pct_amin = pctRt and pctRt.anchorMin or nil,
          pct_amax = pctRt and pctRt.anchorMax or nil,
          pct_pivot = pctRt and pctRt.pivot or nil,
          pct_apos = pctRt and pctRt.anchoredPosition or nil,
          pct_scale = pctRt and pctRt.localScale or nil,
          bg_sd = bgRt and bgRt.sizeDelta or nil,
          txt = txtComp and txtComp.text or nil
        }
        table.insert(diag, string.format('%s(act=%s,parent=%s,anc=(%.1f,%.1f),pos=(%.1f,%.1f),sz=(%.0f,%.0f),sc=(%.2f,%.2f),pct=%s)',
          bname, tostring(go.activeSelf), tostring(go.transform.parent and go.transform.parent.name),
          rt.anchorMin.x, rt.anchorMin.y, rt.anchoredPosition.x, rt.anchoredPosition.y,
          rt.sizeDelta.x, rt.sizeDelta.y, rt.localScale.x, rt.localScale.y,
          tostring(pct and pct.name or 'nil')))
      end
    end
    CS.UnityEngine.Debug.Log('[BBHost-HUD] Bottom-right buttons diag: ' .. table.concat(diag, ' | '))
  end

  -- 3. Apply or Restore PC Action Bar + MB1 Keycap
  local barOrder = {
    { name = 'Btn_skill3', scale = 0.78, label = nil },
    { name = 'Btn_skill1', scale = 0.56, label = 'MB1' },
    { name = 'Btn_skill8', scale = 0.78, label = nil, onlyIfActive = true },
    { name = 'Btn_skill4', scale = 0.78, label = nil },
    { name = 'Btn_skill5', scale = 0.78, label = nil },
    { name = 'Btn_skill7', scale = 0.95, label = nil },
  }

  if is3d then
    local activeSlots = {}
    for _, spec in ipairs(barOrder) do
      local go = ui_obj.v_uiobjects[spec.name]
      if go and (not spec.onlyIfActive or go.activeSelf) then
        table.insert(activeSlots, { go = go, spec = spec })
      end
    end
    local count = #activeSlots
    local baseX = -125
    local stepX = 118
    local baseY = 108
    for idx, item in ipairs(activeSlots) do
      local go = item.go
      local spec = item.spec
      local rt = go:GetComponent(typeof(CS.UnityEngine.RectTransform))
      local slotFromRight = count - idx
      rt.anchorMin = CS.UnityEngine.Vector2(1, 0)
      rt.anchorMax = CS.UnityEngine.Vector2(1, 0)
      rt.pivot = CS.UnityEngine.Vector2(0.5, 0.5)
      rt.localScale = CS.UnityEngine.Vector3(spec.scale, spec.scale, 1)
      rt.anchoredPosition = CS.UnityEngine.Vector2(baseX - slotFromRight * stepX, baseY)

      local pct, bg, txtComp = _bb_find_pctouch_info(go)
      if pct then
        local pctRt = pct:GetComponent(typeof(CS.UnityEngine.RectTransform))
        if pctRt then
          local inv = 0.85 / spec.scale
          pctRt.anchorMin = CS.UnityEngine.Vector2(0.5, 0.5)
          pctRt.anchorMax = CS.UnityEngine.Vector2(0.5, 0.5)
          pctRt.pivot = CS.UnityEngine.Vector2(0.5, 0.5)
          pctRt.localScale = CS.UnityEngine.Vector3(inv, inv, 1)
          pctRt.anchoredPosition = CS.UnityEngine.Vector2(-15 * inv, -(rt.sizeDelta.y * 0.5) - (22 / spec.scale))
        end
        if spec.label and txtComp then
          txtComp.text = spec.label
          if bg then
            local bgRt = bg:GetComponent(typeof(CS.UnityEngine.RectTransform))
            if bgRt and bgRt.sizeDelta.x < 78 then
              bgRt.sizeDelta = CS.UnityEngine.Vector2(78, bgRt.sizeDelta.y)
            end
          end
        end
      end
    end
    if ui_obj._bb_hud_applied_3d ~= true then
      ui_obj._bb_hud_applied_3d = true
      CS.UnityEngine.Debug.Log('[BBHost-HUD] Applied 3D View HUD')
    end
  elseif ui_obj._bb_hud_applied_3d == true then
    -- Only undo what the 3D HUD changed. The skill buttons' own geometry is NOT restored from the cache: it was taken before the saved
    -- battle-button layout loaded, so writing it back would overwrite the player's layout. The game re-applies the layout below.
    for bname, orig in pairs(ui_obj._bb_hud_orig) do
      local go = ui_obj.v_uiobjects[bname]
      if go then
        local pct, bg, txtComp = _bb_find_pctouch_info(go)
        if pct then
          local pctRt = pct:GetComponent(typeof(CS.UnityEngine.RectTransform))
          if pctRt and orig.pct_apos then
            pctRt.anchorMin = orig.pct_amin
            pctRt.anchorMax = orig.pct_amax
            pctRt.pivot = orig.pct_pivot
            pctRt.anchoredPosition = orig.pct_apos
            pctRt.localScale = orig.pct_scale
          end
          if bg and orig.bg_sd then
            local bgRt = bg:GetComponent(typeof(CS.UnityEngine.RectTransform))
            if bgRt then bgRt.sizeDelta = orig.bg_sd end
          end
          if bname == 'Btn_skill1' and txtComp then
            local atkLabel = 'Space'
            if BattleSettingMgr and BattleSettingMgr.v_local_setting_info and BattleSettingMgr.v_local_setting_info.button_basic_attack and BattleSettingMgr.keycode_to_string then
              local okS, s = pcall(function() return BattleSettingMgr:keycode_to_string(BattleSettingMgr.v_local_setting_info.button_basic_attack) end)
              if okS and s and s ~= '' then atkLabel = s end
            end
            txtComp.text = atkLabel
          end
        end
      end
    end
    if ui_obj.load_setting_layout then
      pcall(function() ui_obj:load_setting_layout() end)
    end
    if BattleSettingMgr and BattleSettingMgr._update_input_setting then
      pcall(function() BattleSettingMgr:_update_input_setting() end)
    end
    if MsgGame and Const and Const.MSG_UPDATE_INPUT_SETTING then
      pcall(function() MsgGame:mq_publish2(Const.MSG_UPDATE_INPUT_SETTING) end)
    end
    if ui_obj._bb_hud_applied_3d == true then
      ui_obj._bb_hud_applied_3d = false
      CS.UnityEngine.Debug.Log('[BBHost-HUD] Restored mobile HUD')
    end
  end
end

_G._bb_refresh_active_fight_hud = function()
  local fui = UIMgr and UIMgr:try_get_visible_ui('fight')
  if fui then
    local ok, err = pcall(_bb_apply_fight_hud, fui)
    if not ok then CS.UnityEngine.Debug.LogWarning('[BBHost-HUD] Refresh err: ' .. tostring(err)) end
  end
end

local function _bb_guard_fight_ui(m)
  if type(m) ~= 'table' or m._bb_fight_guarded then return end
  m._bb_fight_guarded = true
  if m.ui_on_show then
    local orig_show = m.ui_on_show
    m.ui_on_show = function(self, ...)
      orig_show(self, ...)
      if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
      local ok, err = pcall(_bb_apply_fight_hud, self)
      if not ok then CS.UnityEngine.Debug.LogWarning('[BBHost-HUD] ui_on_show err: ' .. tostring(err)) end
    end
  end
  for _, fnName in ipairs({'update_ui_visible', 'refresh_pc_touch', 'update_btn_layout'}) do
    if type(m[fnName]) == 'function' then
      local orig_fn = m[fnName]
      m[fnName] = function(self, ...)
        local r = orig_fn(self, ...)
        pcall(_bb_apply_fight_hud, self)
        return r
      end
    end
  end
end

local function _bb_guard_battle_setting_mgr(m)
  local mgr = (type(m) == 'table' and m) or BattleSettingMgr
  if type(mgr) ~= 'table' or mgr._bb_bsm_guarded then return end
  mgr._bb_bsm_guarded = true
  for _, fnName in ipairs({'save_keyboard_setting', 'save_local_setting_info', 'save_online_setting_info', 'reset_local_setting_info_to_default', 'reset_setting_info_to_default'}) do
    if type(mgr[fnName]) == 'function' then
      local orig_fn = mgr[fnName]
      mgr[fnName] = function(self, ...)
        local r = orig_fn(self, ...)
        if not _bb_syncing_keybind and (_G._bb_is_3d_view_active and _G._bb_is_3d_view_active()) then
          if _G._bb_sync_basic_attack_keybind then pcall(_G._bb_sync_basic_attack_keybind) end
          if _G._bb_refresh_active_fight_hud then _G._bb_refresh_active_fight_hud() end
        end
        return r
      end
    end
  end
end

local function _bb_patch_login_version_label(ui)
  if type(ui) == 'table' and ui.v_uicompents and ui.v_uicompents.EditionID_txt then
    local ok, t = pcall(function() return ui.v_uicompents.EditionID_txt.text end)
    if ok and type(t) == 'string' and string.find(t, 'GLAndroid', 1, true) then
      ui.v_uicompents.EditionID_txt.text = string.gsub(t, 'GLAndroid', 'v1.0-Pre-Release-2')
    end
  end
  for _, goname in ipairs({'EditionID_', 'EditionID'}) do
    local go = CS.UnityEngine.GameObject.Find(goname)
    if go then
      local txt = go:GetComponent(typeof(CS.UnityEngine.UI.Text)) or go:GetComponent(typeof(CS.TMPro.TMP_Text))
      if txt and type(txt.text) == 'string' and string.find(txt.text, 'GLAndroid', 1, true) then
        txt.text = string.gsub(txt.text, 'GLAndroid', 'v1.0-Pre-Release-2')
      end
    end
  end
end
local function _bb_guard_login_ui(m)
  if type(m) == 'table' then
    if m.ui_finish_load and not m._bb_login_ver_guarded then
      m._bb_login_ver_guarded = true
      local orig_fl = m.ui_finish_load
      m.ui_finish_load = function(self, ...)
        local r = orig_fl(self, ...)
        _bb_patch_login_version_label(self)
        return r
      end
    end
    if m.ui_on_show and not m._bb_login_show_guarded then
      m._bb_login_show_guarded = true
      local orig_sh = m.ui_on_show
      m.ui_on_show = function(self, ...)
        local r = orig_sh(self, ...)
        _bb_patch_login_version_label(self)
        return r
      end
    end
  end
  if UIMgr and UIMgr.try_get_loaded_ui then
    for _, un in ipairs({'login', 'uilogin', 'ui_login'}) do
      local ok, lui = pcall(function() return UIMgr:try_get_loaded_ui(un) end)
      if ok and lui then _bb_patch_login_version_label(lui) end
    end
  end
  _bb_patch_login_version_label(nil)
end

local function _bb_guard_level_end_diag(modname, m)
  local function log_le(msg)
    CS.UnityEngine.Debug.Log('[BBHost-LevelEndDiag] ' .. tostring(msg))
  end
  if (modname == 'gamelogic.story_mgr.story_mgr' or StoryMgr) and not _G._bb_led_story then
    local sm = (type(m) == 'table' and m) or StoryMgr
    if type(sm) == 'table' and sm.on_end then
      _G._bb_led_story = true
      if sm.on_start then
        local orig_os = sm.on_start
        sm.on_start = function(self, story_id, next_no_anim, is_delay_destroy, can_be_zero, no_skip_story, finish_cb, is_settle_story, ...)
          local validCfg = true
          if type(story_id) == 'number' and story_id <= 0 then
            validCfg = false
          elseif story_id ~= nil and ShareRes and ShareRes.create then
            local okc, cfg = pcall(ShareRes.create, 'story.' .. tostring(story_id))
            if not okc or not cfg then validCfg = false end
          end
          if not validCfg then
            log_le('Skipping invalid StoryMgr.on_start id=' .. tostring(story_id) .. ' (missing story_cfg)')
            if type(finish_cb) == 'function' then pcall(finish_cb) end
            return
          end
          if story_id == 1000007 and _G._bb_story_1000007_completed then
            log_le('Suppressing repeat StoryMgr.on_start id=1000007 after completion')
            if type(finish_cb) == 'function' then pcall(finish_cb) end
            return
          end
          local src_s = ''
          if _G._bb_last_story_started_id == story_id then
            src_s = ' REPEAT src=' .. tostring(debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '\n', ' | ') or '')
          end
          _G._bb_last_story_started_id = story_id
          log_le(string.format('StoryMgr.on_start id=%s delayDestroy=%s settle=%s%s', tostring(story_id), tostring(is_delay_destroy), tostring(is_settle_story), src_s))
          return orig_os(self, story_id, next_no_anim, is_delay_destroy, can_be_zero, no_skip_story, finish_cb, is_settle_story, ...)
        end
      end
      local orig_oe = sm.on_end
      sm.on_end = function(self, not_reset_bgm, ...)
        local sid = self and self.v_story_id
        _G._bb_last_story_ended_id = sid
        if sid ~= nil then
          local validCfg = true
          if type(sid) == 'number' and sid <= 0 then
            validCfg = false
          elseif ShareRes and ShareRes.create then
            local okc, cfg = pcall(ShareRes.create, 'story.' .. tostring(sid))
            if not okc or not cfg then validCfg = false end
          end
          if not validCfg then
            log_le('Guarded StoryMgr.on_end for missing story_cfg id=' .. tostring(sid))
            if self then self.v_story_id = nil end
            return
          end
        end
        local step = self and self.v_cur_step_id
        local dd = self and self.v_is_delay_destroy_ids and sid and self.v_is_delay_destroy_ids[sid]
        local ss = self and self.v_is_settle_story and sid and self.v_is_settle_story[sid]
        local has_cb = self and self.v_story_end_cb_tb and sid and (self.v_story_end_cb_tb[sid] ~= nil)
        local fs_lost = SceneMgr and SceneMgr.v_fs_connect_lost
        local has_ex = TowerMgr and TowerMgr.get_has_exist and TowerMgr:get_has_exist()
        local tb = debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '[\r\n]+', ' | ') or ''
        if #tb > 160 then tb = string.sub(tb, 1, 160) end
        log_le(string.format('StoryMgr.on_end id=%s step=%s delayDestroy=%s settle=%s hasEndCb=%s fsLost=%s hasExist=%s src=[%s]',
          tostring(sid), tostring(step), tostring(dd), tostring(ss), tostring(has_cb), tostring(fs_lost), tostring(has_ex), tb))
        if sid and type(step) == 'number' and SceneMgr and SceneMgr.get_scene_logic_runner and BehaviorMgr and BehaviorMgr.call_scene_logic_event_fun then
          pcall(function()
            local runner = SceneMgr:get_scene_logic_runner()
            local cfg = runner and runner.GetEventCfg and runner:GetEventCfg(12)
            if type(cfg) == 'table' then
              local pending, seen = {}, {}
              for _, ev in ipairs(cfg) do
                if type(ev) == 'table' and type(ev.ConditionActions) == 'table' then
                  for _, ca in ipairs(ev.ConditionActions) do
                    if type(ca) == 'table' and ca.StoryId == sid and type(ca.StepId) == 'number' and ca.StepId > step and not seen[ca.StepId] then
                      seen[ca.StepId] = true
                      table.insert(pending, ca.StepId)
                    end
                  end
                end
              end
              if #pending > 0 then
                table.sort(pending)
                for _, ps in ipairs(pending) do
                  log_le(string.format('Firing skipped story step event sid=%s step=%s (ended at %s)', tostring(sid), tostring(ps), tostring(step)))
                  BehaviorMgr:call_scene_logic_event_fun('on_story_begin', sid, ps)
                  if SceneMgr.c2gs_call_scene then
                    SceneMgr:c2gs_call_scene('on_story_begin', sid, ps, -1)
                  end
                end
              end
            end
          end)
        end
        local r = orig_oe(self, not_reset_bgm, ...)
        if sid == 1000007 then
          _G._bb_story_1000007_completed = true
          log_le('Recorded StoryMgr.on_end completion id=1000007')
        end
        return r
      end
    end
  end
  if (modname == 'manager.utility.timeline_seq_player' or TimeLineSeqPlayer) and not _G._bb_led_tl then
    local tl = (type(m) == 'table' and m) or TimeLineSeqPlayer
    if type(tl) == 'table' and tl.stop then
      _G._bb_led_tl = true
      local orig_stop = tl.stop
      tl.stop = function(is_skip, force, ...)
        log_le(string.format('TimeLineSeqPlayer.stop is_skip=%s force=%s playing=%s needFadeOut=%s',
          tostring(is_skip), tostring(force), tostring(tl.PLAYING_TIMLINE), tostring(tl.need_fade_out)))
        local r = orig_stop(is_skip, force, ...)
        return r
      end
    end
  end
  if (modname == 'manager.sound.video_mgr' or VideoMgr) and not _G._bb_led_vid then
    local vm = (type(m) == 'table' and m) or VideoMgr
    if type(vm) == 'table' and vm.on_play_video then
      _G._bb_led_vid = true
      local orig_pv = vm.on_play_video
      vm.on_play_video = function(self, video_name, is_skip, end_cb, ...)
        log_le(string.format('VideoMgr.on_play_video name=%s is_skip=%s hasCb=%s', tostring(video_name), tostring(is_skip), tostring(end_cb ~= nil)))
        return orig_pv(self, video_name, is_skip, end_cb, ...)
      end
      if vm.stop then
        local orig_vs = vm.stop
        vm.stop = function(self, ...)
          log_le('VideoMgr.stop cur=' .. tostring(self and self.v_cur_video_url))
          return orig_vs(self, ...)
        end
      end
    end
  end
  if (modname == 'manager.scene.scenemanager' or SceneMgr) and not _G._bb_led_sm then
    local smgr = (type(m) == 'table' and m) or SceneMgr
    if type(smgr) == 'table' and smgr.c2gs_call_scene then
      _G._bb_led_sm = true
      local orig_c2gs = smgr.c2gs_call_scene
      smgr.c2gs_call_scene = function(self, method, ...)
        local ms = tostring(method)
        if ms == 'on_timeline_end' then
          local a1 = ...
          if tostring(a1) == 'scene_timeline_FX_prologue_dim2' then
            _G._bb_sent_dim2_end = (_G._bb_sent_dim2_end or 0) + 1
            if _G._bb_sent_dim2_end > 1 then
              return
            end
          end
        end
        if ms == 'on_story_end' or ms == 'on_timeline_end' or ms == 'on_timeline_start' or ms == 'fight_end' or ms == 'pass_room' or (self and self.v_fs_connect_lost) then
          local has_ex = TowerMgr and TowerMgr.get_has_exist and TowerMgr:get_has_exist()
          local a1, a2, a3 = ...
          log_le(string.format('c2gs_call_scene method=%s args=(%s,%s,%s) fsLost=%s hasExist=%s',
            ms, tostring(a1), tostring(a2), tostring(a3), tostring(self and self.v_fs_connect_lost), tostring(has_ex)))
        end
        return orig_c2gs(self, method, ...)
      end
    end
  end
  if BehaviorMgr and not _G._bb_led_bm then
    _G._bb_led_bm = true
    if BehaviorMgr.call_scene_logic_event_fun then
      local orig_cslef = BehaviorMgr.call_scene_logic_event_fun
      BehaviorMgr.call_scene_logic_event_fun = function(self, ev, ...)
        local es = tostring(ev)
        if string.find(es, 'story') or string.find(es, 'TIMELINE') or string.find(es, 'FIGHT') or string.find(es, 'VIDEO') then
          log_le('BehaviorMgr.call_scene_logic_event_fun ev=' .. es .. ' arg1=' .. tostring((...)))
        end
        return orig_cslef(self, ev, ...)
      end
    end
  end
  if (modname == 'gamelogic.tower_mgr.tower_mgr' or TowerMgr) and not _G._bb_led_tm then
    local tm = (type(m) == 'table' and m) or TowerMgr
    if type(tm) == 'table' and tm.on_chapter_node_save then
      _G._bb_led_tm = true
      local orig_ocns = tm.on_chapter_node_save
      tm.on_chapter_node_save = function(self, data, ...)
        log_le('TowerMgr.on_chapter_node_save node=' .. tostring(type(data) == 'table' and data.node_id or 'nil'))
        return orig_ocns(self, data, ...)
      end
      if tm.req_chapter_node_save then
        local orig_rcns = tm.req_chapter_node_save
        tm.req_chapter_node_save = function(self, node_id, cb, ...)
          log_le('TowerMgr.req_chapter_node_save node=' .. tostring(node_id))
          return orig_rcns(self, node_id, cb, ...)
        end
      end
      if tm.tower_settle then
        local orig_ts = tm.tower_settle
        tm.tower_settle = function(self, ...)
          log_le('TowerMgr.tower_settle')
          return orig_ts(self, ...)
        end
      end
      if tm.update_tower_progress then
        local orig_utp = tm.update_tower_progress
        tm.update_tower_progress = function(self, data, ...)
          log_le('TowerMgr.update_tower_progress')
          return orig_utp(self, data, ...)
        end
      end
    end
  end
  local sl_mod = (modname == 'manager.scene.scene_logic' and m) or (package and package.loaded and package.loaded['manager.scene.scene_logic'])
  if type(sl_mod) == 'table' and sl_mod.fight_end and not sl_mod._bb_led_sl then
    sl_mod._bb_led_sl = true
    local orig_fe = sl_mod.fight_end
    sl_mod.fight_end = function(self, is_win, ...)
      local sid = StoryMgr and StoryMgr.get_cur_play_story_id and StoryMgr:get_cur_play_story_id()
      local is_ss = sid and StoryMgr and StoryMgr.check_story_is_settle_story and StoryMgr:check_story_is_settle_story(sid)
      log_le(string.format('SceneLogic.fight_end is_win=%s cur_story=%s is_settle_story=%s', tostring(is_win), tostring(sid), tostring(is_ss)))
      return orig_fe(self, is_win, ...)
    end
    if sl_mod._on_story_end then
      local orig_ose = sl_mod._on_story_end
      sl_mod._on_story_end = function(self, msg, ...)
        log_le('SceneLogic._on_story_end hasDelay=' .. tostring(self and self.v_delay_fight_end_data ~= nil))
        return orig_ose(self, msg, ...)
      end
    end
  end
  local slr_mod = (modname == 'manager.scene.scene_logic_runner' and m) or (package and package.loaded and package.loaded['manager.scene.scene_logic_runner'])
  if type(slr_mod) == 'table' and slr_mod.on_func_npc_interact_end and not slr_mod._bb_led_slr_npc then
    slr_mod._bb_led_slr_npc = true
    local orig_ofnie = slr_mod.on_func_npc_interact_end
    slr_mod.on_func_npc_interact_end = function(self, npc_id, ...)
      _G._bb_last_ofnie_npc_id = npc_id
      local is_story_npc = false
      local rid = nil
      local matched_npc_id = npc_id
      local direct_match = false
      local first_prologue_npc_id = nil
      pcall(function()
        local sl = SceneMgr and SceneMgr.get_scene_logic and SceneMgr:get_scene_logic()
        local rm = (sl and sl.v_room) or (TowerMgr and TowerMgr.get_cur_room and TowerMgr:get_cur_room())
        rid = rm and rm.v_room_id
        local cfg = self and self.GetEventCfg and self:GetEventCfg(6)
        if type(cfg) == 'table' then
          for _, ev in ipairs(cfg) do
            if type(ev) == 'table' and (not ev.ConditionVariable or ev.ConditionVariable == '') and type(ev.ConditionActions) == 'table' then
              for _, ca in ipairs(ev.ConditionActions) do
                if type(ca) == 'table' then
                  if ca.NPCId == npc_id then
                    direct_match = true
                    if (not ca.ConditionVariable or ca.ConditionVariable == '') and (not ca.FinishMarkVariable or ca.FinishMarkVariable == '') and type(ca.Actions) == 'table' then
                      for _, act in ipairs(ca.Actions) do
                        if type(act) == 'table' and act.Type == 10 then
                          is_story_npc = true
                          break
                        end
                      end
                    end
                  elseif first_prologue_npc_id == nil and ca.NPCId ~= nil and (not ca.ConditionVariable or ca.ConditionVariable == '') then
                    first_prologue_npc_id = ca.NPCId
                  end
                end
              end
            end
          end
        end
      end)
      local in_prologue = (_G._bb_is_prologue_active and _G._bb_is_prologue_active()) or false
      if in_prologue and not direct_match and first_prologue_npc_id ~= nil then
        matched_npc_id = first_prologue_npc_id
      end
      if in_prologue and rid ~= nil then
        if _G._bb_fired_prologue_npcs_rid ~= rid then
          _G._bb_fired_prologue_npcs_rid = rid
          _G._bb_fired_prologue_npcs = {}
        end
        if _G._bb_fired_prologue_npcs[matched_npc_id] then
          return
        end
        _G._bb_fired_prologue_npcs[matched_npc_id] = true
        if matched_npc_id ~= npc_id then
          log_le(string.format('Remapped prologue NPCId %s -> %s room=%s', tostring(npc_id), tostring(matched_npc_id), tostring(rid)))
        else
          log_le(string.format('SceneLogicRunner.on_func_npc_interact_end npc_id=%s room=%s', tostring(matched_npc_id), tostring(rid)))
        end
        local ret = orig_ofnie(self, matched_npc_id, ...)
        if SceneMgr and SceneMgr.c2gs_call_scene then
          pcall(SceneMgr.c2gs_call_scene, SceneMgr, 'on_func_npc_interact_end', matched_npc_id)
        end
        return ret
      end
      log_le('SceneLogicRunner.on_func_npc_interact_end npc_id=' .. tostring(npc_id))
      if is_story_npc and rid == 101505 and npc_id == 101505 then
        if _G._bb_fired_story_npcs_rid ~= rid then
          _G._bb_fired_story_npcs_rid = rid
          _G._bb_fired_story_npcs = {}
        end
        if _G._bb_fired_story_npcs[npc_id] then
          log_le(string.format('Suppressed repeat story-NPC interact npc=%s room=%s', tostring(npc_id), tostring(rid)))
          return
        end
        _G._bb_fired_story_npcs[npc_id] = true
        local ret = orig_ofnie(self, npc_id, ...)
        pcall(function()
          if self and self.remove_functional_npc then
            self:remove_functional_npc(npc_id)
            log_le(string.format('Removed one-shot story NPC npc=%s room=%s', tostring(npc_id), tostring(rid)))
          end
        end)
        return ret
      end
      return orig_ofnie(self, npc_id, ...)
    end
  end
  local rm_mod = (modname == 'gamelogic.tower_mgr.room' and m) or (package and package.loaded and package.loaded['gamelogic.tower_mgr.room'])
  if type(rm_mod) == 'table' and rm_mod.on_fight_end and not rm_mod._bb_led_rm then
    rm_mod._bb_led_rm = true
    local orig_rofe = rm_mod.on_fight_end
    rm_mod.on_fight_end = function(self, is_win, ...)
      pcall(function()
        local rid = self and self.v_room_id
        local ft = TowerMgr and TowerMgr.get_fight_type and TowerMgr:get_fight_type()
        local nid = TowerMgr and TowerMgr.get_cur_node_id and TowerMgr:get_cur_node_id()
        local is_end = self and self.v_tower and self.v_tower.is_end_room and self.v_tower:is_end_room()
        local ncfg = nid and ShareRes and ShareRes.get_chapter_node_cfg and ShareRes.get_chapter_node_cfg(nid)
        local lrid = type(ncfg) == 'table' and ncfg.LastRoomId or 'nil'
        local frid = type(ncfg) == 'table' and ncfg.FirstRoomId or 'nil'
        local rcfg = self and self.v_tower and self.v_tower.get_room_cfg and self.v_tower:get_room_cfg()
        local edir = type(rcfg) == 'table' and rcfg.EndDir or 'nil'
        local rnum = self and self.v_tower and self.v_tower.v_room_num or 'nil'
        local pass_all = self and self.v_tower and self.v_tower.check_pass_all_room and self.v_tower:check_pass_all_room()
        log_le(string.format('Room.on_fight_end is_win=%s room=%s rnum=%s fightType=%s node=%s first=%s last=%s endDir=%s isEnd=%s passAll=%s',
          tostring(is_win), tostring(rid), tostring(rnum), tostring(ft), tostring(nid), tostring(frid), tostring(lrid), tostring(edir), tostring(is_end), tostring(pass_all)))
      end)
      local ret = orig_rofe(self, is_win, ...)
      return ret
    end
    if rm_mod.check_auto_tp_next_floor then
      local orig_cat = rm_mod.check_auto_tp_next_floor
      rm_mod.check_auto_tp_next_floor = function(self, ...)
        local nid = TowerMgr and TowerMgr.get_cur_node_id and TowerMgr:get_cur_node_id()
        local cfg = nid and ShareRes and ShareRes.get_chapter_node_cfg and ShareRes.get_chapter_node_cfg(nid)
        local last_id = type(cfg) == 'table' and cfg.LastRoomId or 'nil'
        local first_save = nid and ChapterMgr and ChapterMgr.check_node_is_first_save_suc and ChapterMgr:check_node_is_first_save_suc(nid)
        log_le(string.format('Room.check_auto_tp_next_floor room=%s node=%s lastRoom=%s firstSave=%s',
          tostring(self and self.v_room_id), tostring(nid), tostring(last_id), tostring(first_save)))
        local ok_cat, res_cat = pcall(orig_cat, self, ...)
        if not ok_cat then
          log_le('Room.check_auto_tp_next_floor ERR: ' .. tostring(res_cat))
        end
        if ok_cat then return res_cat end
      end
    end
    if rm_mod._response_interact_with_door then
      local orig_rid = rm_mod._response_interact_with_door
      rm_mod._response_interact_with_door = function(self, msg, ...)
        pcall(function()
          local is_in = type(msg) == 'table' and msg.mm_x
          local tp_idx = type(msg) == 'table' and msg.mm_obj
          local is_fe = self and ((self.is_fight_end and self:is_fight_end()) or (self.v_is_fight_end == true))
          local cond = self and self.v_tower and self.v_tower.get_tp_condition and self.v_tower:get_tp_condition(self.v_room_num, tp_idx)
          local cond_s = type(cond) == 'table' and table.concat(cond, ',') or tostring(cond)
          CS.UnityEngine.Debug.Log(string.format('[BBHost-TPDiag] Room._response_interact_with_door room=%s rnum=%s tp_idx=%s is_in=%s is_fe=%s cond=[%s]',
            tostring(self and self.v_room_id), tostring(self and self.v_room_num), tostring(tp_idx), tostring(is_in), tostring(is_fe), cond_s))
        end)
        return orig_rid(self, msg, ...)
      end
    end
  end
  local sr_mod = (modname == 'manager.scene.scene_rpc' and m) or (package and package.loaded and package.loaded['manager.scene.scene_rpc'])
  if type(sr_mod) == 'table' and not sr_mod._bb_led_sr then
    sr_mod._bb_led_sr = true
    if sr_mod.play_fight_end_anim_state then
      local orig_pfea = sr_mod.play_fight_end_anim_state
      sr_mod.play_fight_end_anim_state = function(self, is_skip, ...)
        log_le('SceneRpc.play_fight_end_anim_state is_skip=' .. tostring(is_skip))
        return orig_pfea(self, is_skip, ...)
      end
    end
    if sr_mod.tower_settle then
      local orig_sts = sr_mod.tower_settle
      sr_mod.tower_settle = function(self, ...)
        log_le('SceneRpc.tower_settle')
        return orig_sts(self, ...)
      end
    end
  end
  local ncb_mod = (modname == 'network.network_notify_cb' and m) or (package and package.loaded and package.loaded['network.network_notify_cb'])
  if type(ncb_mod) == 'table' and not ncb_mod._bb_led_ncb then
    ncb_mod._bb_led_ncb = true
    for _, k in ipairs({'gs2c_fight_end', 'gs2c_chapter_node_save', 'on_chapter_node_save', 'gs2c_tower_progress'}) do
      if type(ncb_mod[k]) == 'function' then
        local orig_cb = ncb_mod[k]
        ncb_mod[k] = function(...)
          log_le('NotifyCb.' .. k)
          return orig_cb(...)
        end
      end
    end
  end
  local net_mod = (modname == 'network.network' and m) or (package and package.loaded and package.loaded['network.network']) or Network
  if type(net_mod) == 'table' and net_mod.v_notify_pool and not net_mod._bb_led_np then
    net_mod._bb_led_np = true
    for _, k in ipairs({'gs2c_fight_end', 'gs2c_chapter_node_save', 'gs2c_tower_progress'}) do
      local orig_fn = net_mod.v_notify_pool[k]
      if type(orig_fn) == 'function' then
        net_mod.v_notify_pool[k] = function(data, ...)
          local extra = ''
          if type(data) == 'table' then
            extra = string.format(' is_win=%s node=%s', tostring(data.is_win), tostring(data.node_id))
          end
          log_le('NotifyPool.' .. k .. extra)
          return orig_fn(data, ...)
        end
      end
    end
  end
  local tw_mod = (modname == 'gamelogic.tower_mgr.tower' and m) or (package and package.loaded and package.loaded['gamelogic.tower_mgr.tower'])
  if type(tw_mod) == 'table' and tw_mod.on_pass_room and not tw_mod._bb_led_tw then
    tw_mod._bb_led_tw = true
    local orig_opr = tw_mod.on_pass_room
    tw_mod.on_pass_room = function(self, is_win, ...)
      local rid = (self and self.get_room_id and self:get_room_id()) or (self and self.v_cur_room and self.v_cur_room.v_room_id)
      log_le(string.format('Tower.on_pass_room room_id=%s v_room_num=%s is_win=%s',
        tostring(rid), tostring(self and self.v_room_num), tostring(is_win)))
      return orig_opr(self, is_win, ...)
    end
  end
  if type(net_mod) == 'table' and net_mod.call and not net_mod._bb_led_net then
    net_mod._bb_led_net = true
    local orig_net_call = net_mod.call
    net_mod.call = function(self, proto_name, body, callback, timeout, need_wait, ...)
      if proto_name == 'c2gs_slated_settlement' or proto_name == 'c2gs_chapter_quit'
         or proto_name == 'c2gs_tp_room' or proto_name == 'c2gs_enter_room'
         or proto_name == 'c2gs_tp_next_room' or proto_name == 'c2gs_tp_next_room_by_map' then
        log_le(string.format('Network.call(%s) conn=%s fs=%s lockFs=%s',
          tostring(proto_name), tostring(self and self.v_conn ~= nil), tostring(self and self.v_fs_conn ~= nil), tostring(self and self.v_is_lock_fs)))
        local orig_cb = callback
        callback = function(ok, resp, ...)
          local ec = type(resp) == 'table' and resp.errcode or 'nil'
          log_le(string.format('Network.resp(%s) ok=%s errcode=%s', tostring(proto_name), tostring(ok), tostring(ec)))
          if orig_cb then return orig_cb(ok, resp, ...) end
        end
      elseif proto_name == 'c2gs_call_scene' and type(body) == 'table' then
        local ms = tostring(body.method)
        if ms == 'fight_end' or ms == 'on_story_end' or ms == 'on_timeline_end' or ms == 'on_timeline_start' or ms == 'pass_room' then
          log_le(string.format('Network.call(c2gs_call_scene) m=%s conn=%s fs=%s lockFs=%s',
            ms, tostring(self and self.v_conn ~= nil), tostring(self and self.v_fs_conn ~= nil), tostring(self and self.v_is_lock_fs)))
          local orig_cb = callback
          callback = function(ok, resp, ...)
            local ec = type(resp) == 'table' and resp.errcode or 'nil'
            local msg_s = type(resp) == 'table' and (resp.msg or resp.result or '') or tostring(resp)
            log_le(string.format('Network.resp(c2gs_call_scene) m=%s ok=%s errcode=%s msg=%s',
              ms, tostring(ok), tostring(ec), tostring(msg_s)))
            if orig_cb then return orig_cb(ok, resp, ...) end
          end
        end
      end
      return orig_net_call(self, proto_name, body, callback, timeout, need_wait, ...)
    end
  end
end

local function _bb_guard_climbing_tower(m)
  if type(m) ~= 'table' or m._bb_guarded then return end
  m._bb_guarded = true
  if type(m.on_btn_start_click) == 'function' then
    local orig = m.on_btn_start_click
    m.on_btn_start_click = function(self, ...)
      if not self or not self.v_select_item then
        return
      end
      return orig(self, ...)
    end
  end
end

local function _bb_guard_functional_npc_mgr(m)
  if type(m) ~= 'table' or m._bb_guarded then return end
  m._bb_guarded = true
  if type(m.show_collection_tip) == 'function' then
    local orig = m.show_collection_tip
    m.show_collection_tip = function(self, ...)
      local ok, r1, r2 = pcall(orig, self, ...)
      if not ok then
        CS.UnityEngine.Debug.LogWarning('[BBHost-Guard] functional_npc_mgr.show_collection_tip suppressed: ' .. tostring(r1))
        return
      end
      return r1, r2
    end
  end
  local mt = getmetatable(m)
  if type(mt) == 'table' and type(mt.__index) == 'table' then
    _bb_guard_functional_npc_mgr(mt.__index)
  end
end

local function _bb_pack(...)
  return { n = select('#', ...), ... }
end

local function _bb_unpack(values, first)
  return (table.unpack or unpack)(values, first, values.n)
end

local function _bb_chapter_detail_state(ui, method)
  local node24_cleared = 'unknown'
  local current_node = 'unknown'
  local current_room = 'unknown'
  local node24_first_room = 'unknown'
  local node24_last_room = 'unknown'
  local episode_id = 'unknown'
  local chapter_state = {}
  local ui_state = {}
  if type(ui) == 'table' then
    for key, value in pairs(ui) do
      local key_name = string.lower(tostring(key))
      if type(value) ~= 'table' and type(value) ~= 'function'
         and (string.find(key_name, 'chapter', 1, true) or string.find(key_name, 'node', 1, true)
           or string.find(key_name, 'progress', 1, true) or string.find(key_name, 'story', 1, true)
           or string.find(key_name, 'point', 1, true) or string.find(key_name, 'area', 1, true)) then
        table.insert(ui_state, tostring(key) .. '=' .. tostring(value))
      end
    end
  end
  pcall(function()
    if ChapterMgr and ChapterMgr.check_node_is_first_save_suc then
      node24_cleared = tostring(ChapterMgr:check_node_is_first_save_suc(24))
    end
    if TowerMgr and TowerMgr.get_cur_node_id then
      current_node = tostring(TowerMgr:get_cur_node_id())
    end
    local room = TowerMgr and TowerMgr.get_cur_room and TowerMgr:get_cur_room()
    if room then current_room = tostring(room.v_room_id) end
    local node_cfg = ShareRes and ShareRes.get_chapter_node_cfg and ShareRes.get_chapter_node_cfg(24)
    if type(node_cfg) == 'table' then
      node24_first_room = tostring(node_cfg.FirstRoomId)
      node24_last_room = tostring(node_cfg.LastRoomId)
      episode_id = tostring(node_cfg.EpisodeId)
      if ChapterMgr and ChapterMgr.get_chapter_by_episode then
        local chapter = ChapterMgr:get_chapter_by_episode(node_cfg.EpisodeId)
        if type(chapter) == 'table' then
          for key, value in pairs(chapter) do
            local key_name = string.lower(tostring(key))
            if string.find(key_name, 'node', 1, true) or string.find(key_name, 'progress', 1, true)
               or string.find(key_name, 'story', 1, true) or string.find(key_name, 'clear', 1, true)
               or string.find(key_name, 'finish', 1, true) or string.find(key_name, 'save', 1, true)
               or string.find(key_name, 'point', 1, true) then
              if type(value) ~= 'table' and type(value) ~= 'function' then
                table.insert(chapter_state, tostring(key) .. '=' .. tostring(value))
              elseif type(value) == 'table' then
                local values = {}
                for child_key, child_value in pairs(value) do
                  if type(child_value) ~= 'table' and type(child_value) ~= 'function' then
                    table.insert(values, tostring(child_key) .. ':' .. tostring(child_value))
                    if #values >= 32 then break end
                  end
                end
                table.sort(values)
                table.insert(chapter_state, tostring(key) .. '={' .. table.concat(values, ',') .. '}')
              end
            end
          end
        end
      end
    end
  end)
  table.sort(chapter_state)
  table.sort(ui_state)
  local function config_values(getter, config_id)
    if not ShareRes or type(ShareRes[getter]) ~= 'function' then return '<getter unavailable>' end
    local ok, config = pcall(ShareRes[getter], config_id)
    if not ok then return '<lookup failed: ' .. tostring(config) .. '>' end
    if type(config) ~= 'table' then return tostring(config) end
    local values = {}
    for key, value in pairs(config) do
      local key_name = string.lower(tostring(key))
      if type(value) ~= 'table' and type(value) ~= 'function'
         and (string.find(key_name, 'id', 1, true) or string.find(key_name, 'progress', 1, true)
           or string.find(key_name, 'clear', 1, true) or string.find(key_name, 'finish', 1, true)
           or string.find(key_name, 'story', 1, true)) then
        table.insert(values, tostring(key) .. '=' .. tostring(value))
      end
    end
    table.sort(values)
    return table.concat(values, ',')
  end
  local point14 = config_values('get_chapter_point_cfg', 100014)
  local point16 = config_values('get_chapter_point_cfg', 100016)
  local area16 = config_values('get_chapter_area_cfg', 16)
  CS.UnityEngine.Debug.LogWarning(string.format(
    '[BBHost-Guard] ui_chapter_detail.%s progress: ui_fields=[%s] chapter_episode=%s node24_first_save=%s node24_rooms=%s-%s current_node=%s current_room=%s chapter_flags=[%s] point100014={%s} point100016={%s} area16={%s}',
    tostring(method), table.concat(ui_state, ';'), episode_id, node24_cleared, node24_first_room, node24_last_room,
    current_node, current_room, table.concat(chapter_state, ';'), point14, point16, area16))
end

local function _bb_guard_nil_pairs(func, label)
  if type(func) ~= 'function' or not debug or not debug.getupvalue then return false end
  local original_pairs = pairs
  local safe_pairs = function(value)
    if value == nil then
      CS.UnityEngine.Debug.LogWarning('[BBHost-Guard] ' .. tostring(label) .. ' skipped nil table iteration')
      return function() return nil end, nil, nil
    end
    return original_pairs(value)
  end
  local installed = false
  if debug.upvaluejoin and debug.setupvalue then
    for i = 1, 100 do
      local name = debug.getupvalue(func, i)
      if name == nil then break end
      if name == '_ENV' then
        local _, env = debug.getupvalue(func, i)
        if type(env) == 'table' then
          local scoped_env = setmetatable({ pairs = safe_pairs }, { __index = env, __newindex = env })
          local function env_holder() return _ENV end
          if debug.setupvalue(env_holder, 1, scoped_env) then
            debug.upvaluejoin(func, i, env_holder, 1)
            installed = true
          end
        end
        break
      end
    end
  end
  if not installed and setfenv and getfenv then
    local env = getfenv(func)
    if type(env) == 'table' then
      local scoped_env = setmetatable({ pairs = safe_pairs }, { __index = env, __newindex = env })
      setfenv(func, scoped_env)
      installed = true
    end
  end
  return installed
end

local function _bb_chapter_area_ids(ui)
  local ids = {}
  if type(ui) == 'table' then
    for key, value in pairs(ui) do
      if string.find(string.lower(tostring(key)), 'area', 1, true) and type(value) == 'table' then
        for id in pairs(value) do
          if type(id) == 'number' then table.insert(ids, tostring(id)) end
        end
      end
    end
  end
  table.sort(ids)
  return #ids > 0 and table.concat(ids, ',') or '<not exposed on UI>'
end

local function _bb_chapter_area_exists(ui, requested_area)
  if type(ui) ~= 'table' then return nil end
  local found_area_table = false
  for key, value in pairs(ui) do
    if string.find(string.lower(tostring(key)), 'area', 1, true) and type(value) == 'table' then
      found_area_table = true
      if value[requested_area] ~= nil then return true end
    end
  end
  return found_area_table and false or nil
end

local function _bb_guard_chapter_detail_ui(m)
  if type(m) ~= 'table' or m._bb_chapter_detail_guarded then return end
  m._bb_chapter_detail_guarded = true
  if type(m.clear_group_item) == 'function' then
    if not _bb_guard_nil_pairs(m.clear_group_item, 'ui_chapter_detail.clear_group_item') then
      local orig_clear = m.clear_group_item
      m.clear_group_item = function(self, ...)
        local result = _bb_pack(pcall(orig_clear, self, ...))
        if result[1] then return _bb_unpack(result, 2) end
        local err = tostring(result[2])
        if not string.find(err, 'for iterator', 1, true) or not string.find(err, 'nil', 1, true) then
          error(result[2], 0)
        end
        _bb_chapter_detail_state(self, 'clear_group_item')
        CS.UnityEngine.Debug.LogWarning('[BBHost-Guard] ui_chapter_detail.clear_group_item skipped nil table iteration')
      end
    end
  end
  if type(m.refresh_button_state) == 'function' then
    local orig_refresh_button_state = m.refresh_button_state
    m.refresh_button_state = function(self, ...)
      if type(self) ~= 'table' or type(self.v_uiobjects) ~= 'table' then
        CS.UnityEngine.Debug.LogWarning(string.format(
          '[BBHost-Guard] ui_chapter_detail.refresh_button_state skipped: v_uiobjects=%s source=%s',
          tostring(type(self) == 'table' and self.v_uiobjects or nil),
          tostring(debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '[\r\n]+', ' | ') or '<unavailable>')))
        _bb_chapter_detail_state(self, 'refresh_button_state')
        return
      end
      return orig_refresh_button_state(self, ...)
    end
  end
  if type(m.refresh_chapter_txt) == 'function' then
    local orig_refresh_chapter_txt = m.refresh_chapter_txt
    m.refresh_chapter_txt = function(self, ...)
      if type(self) ~= 'table' or type(self.v_uicompents) ~= 'table' then
        CS.UnityEngine.Debug.LogWarning(string.format(
          '[BBHost-Guard] ui_chapter_detail.refresh_chapter_txt skipped: v_uicompents=%s',
          tostring(type(self) == 'table' and self.v_uicompents or nil)))
        return
      end
      return orig_refresh_chapter_txt(self, ...)
    end
  end
  if type(m.refresh_all_detail_group) == 'function' then
    local orig_refresh_all = m.refresh_all_detail_group
    m.refresh_all_detail_group = function(self, ...)
      local res = _bb_pack(orig_refresh_all(self, ...))
      if type(self) == 'table' and type(self.v_all_area_data) == 'table'
         and type(self.v_detail_group_item_map) == 'table'
         and type(self.create_single_detail_group) == 'function' then
        local indices = {}
        for idx, data in pairs(self.v_all_area_data) do
          if type(idx) == 'number' and type(data) == 'table' then
            table.insert(indices, idx)
          end
        end
        table.sort(indices)
        for _, idx in ipairs(indices) do
          local data = self.v_all_area_data[idx]
          local area_id = type(data.area_cfg) == 'table' and data.area_cfg.Id or nil
          if area_id ~= nil and self.v_detail_group_item_map[area_id] == nil then
            CS.UnityEngine.Debug.LogWarning(string.format(
              '[BBHost-Guard] ui_chapter_detail.refresh_all_detail_group creating sparse area idx=%s area=%s',
              tostring(idx), tostring(area_id)))
            self:create_single_detail_group(idx, data)
          end
        end
      end
      return _bb_unpack(res, 1)
    end
  end
  if type(m.refresh) == 'function' then
    local orig_refresh = m.refresh
    m.refresh = function(self, ...)
      _bb_chapter_detail_state(self, 'refresh')
      return orig_refresh(self, ...)
    end
  end
  if type(m.move_to_target_area_point) == 'function' then
    local orig_move = m.move_to_target_area_point
    m.move_to_target_area_point = function(self, ...)
      local requested = {}
      for i = 1, select('#', ...) do
        local value = select(i, ...)
        if type(value) == 'number' then table.insert(requested, tostring(value)) end
      end
      local requested_area = select(1, ...)
      if type(requested_area) == 'number' and requested_area < 1000
         and _bb_chapter_area_exists(self, requested_area) == false then
        CS.UnityEngine.Debug.LogWarning(string.format(
          '[BBHost-Guard] ui_chapter_detail.move_to_target_area_point skipped absent area=%s point=%s configured_areas=%s source=%s',
          tostring(requested_area), tostring(select(2, ...)), _bb_chapter_area_ids(self),
          tostring(debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '[\r\n]+', ' | ') or '<unavailable>')))
        return false
      end
      if table.concat(requested, ',') ~= '' then
        CS.UnityEngine.Debug.Log(string.format(
          '[BBHost-Guard] ui_chapter_detail.move_to_target_area_point lookup requested=%s configured_areas=%s',
          table.concat(requested, ','), _bb_chapter_area_ids(self)))
      end
      if type(self) == 'table' and type(requested_area) == 'number'
         and type(self.v_detail_group_item_map) == 'table'
         and self.v_detail_group_item_map[requested_area] == nil
         and type(self.v_all_area_data) == 'table'
         and type(self.create_single_detail_group) == 'function' then
        for idx, data in pairs(self.v_all_area_data) do
          if type(data) == 'table' and type(data.area_cfg) == 'table' and data.area_cfg.Id == requested_area then
            CS.UnityEngine.Debug.LogWarning(string.format(
              '[BBHost-Guard] ui_chapter_detail.move_to_target_area_point created missing group idx=%s area=%s',
              tostring(idx), tostring(requested_area)))
            self:create_single_detail_group(idx, data)
            break
          end
        end
      end
      return orig_move(self, ...)
    end
  end
  local area_methods = {}
  for name, fn in pairs(m) do
    local method_name = string.lower(tostring(name))
    if type(fn) == 'function' and name ~= 'move_to_target_area_point'
       and (string.find(method_name, 'area', 1, true) or string.find(method_name, 'point', 1, true))
       and (string.find(method_name, 'target', 1, true) or string.find(method_name, 'focus', 1, true) or string.find(method_name, 'move', 1, true)) then
      table.insert(area_methods, name)
    end
  end
  for _, name in ipairs(area_methods) do
    local method_name_capture = name
    local orig = m[name]
    m[name] = function(self, ...)
      local requested_area = select(1, ...)
      if type(requested_area) == 'number' and requested_area < 1000
         and _bb_chapter_area_exists(self, requested_area) == false then
        CS.UnityEngine.Debug.LogWarning(string.format(
          '[BBHost-Guard] ui_chapter_detail.%s skipped absent area=%s configured_areas=%s source=%s',
          tostring(method_name_capture), tostring(requested_area), _bb_chapter_area_ids(self),
          tostring(debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '[\r\n]+', ' | ') or '<unavailable>')))
        return false
      end
      local requested = {}
      for i = 1, select('#', ...) do
        local value = select(i, ...)
        if type(value) == 'number' then table.insert(requested, tostring(value)) end
      end
      if string.find(table.concat(requested, ','), '16', 1, true)
         or string.find(table.concat(requested, ','), '17', 1, true) then
        CS.UnityEngine.Debug.Log(string.format(
          '[BBHost-Guard] ui_chapter_detail.%s lookup requested=%s configured_areas=%s',
          tostring(method_name_capture), table.concat(requested, ','), _bb_chapter_area_ids(self)))
      end
      return orig(self, ...)
    end
  end
end

local function _bb_guard_chapter_detail_info(m)
  if type(m) ~= 'table' or m._bb_chapter_detail_info_guarded then return end
  m._bb_chapter_detail_info_guarded = true
  if type(m.try_move_to_target_area_point) == 'function' then
    local orig_try_move = m.try_move_to_target_area_point
    m.try_move_to_target_area_point = function(self, ...)
      local requested_area = select(1, ...)
      local detail_ui = UIMgr and UIMgr.try_get_loaded_ui and UIMgr:try_get_loaded_ui('ui_chapter_detail')
      if type(requested_area) == 'number' and requested_area < 1000
         and _bb_chapter_area_exists(detail_ui, requested_area) == false then
        CS.UnityEngine.Debug.LogWarning(string.format(
          '[BBHost-Guard] ui_chapter_detail_info.try_move_to_target_area_point skipped absent area=%s configured_areas=%s source=%s',
          tostring(requested_area), _bb_chapter_area_ids(detail_ui),
          tostring(debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '[\r\n]+', ' | ') or '<unavailable>')))
        return false
      end
      return orig_try_move(self, ...)
    end
  end
end

local function _bb_guard_scene_logic_npc(m)
  if type(m) ~= 'table' or m._bb_scene_logic_npc_guarded then return end
  m._bb_scene_logic_npc_guarded = true
  for name, fn in pairs(m) do
    local lower_name = string.lower(tostring(name))
    local covers_read_functional_npc = false
    if type(fn) == 'function' and debug and debug.getinfo then
      local info = debug.getinfo(fn, 'S')
      local source = info and string.lower(tostring(info.source)) or ''
      covers_read_functional_npc = string.find(source, 'scene_logic.lua', 1, true) ~= nil
        and type(info.linedefined) == 'number' and type(info.lastlinedefined) == 'number'
        and info.linedefined <= 1018 and info.lastlinedefined >= 1018
    end
    if type(fn) == 'function' and (string.find(lower_name, 'functional_npc', 1, true) or covers_read_functional_npc) then
      local method_name_capture = name
      local orig = fn
      m[name] = function(...)
        for i = 1, select('#', ...) do
          local npc_id = select(i, ...)
          if type(npc_id) == 'number' and npc_id < 0 and npc_id % 1 == 0 then
            local source = debug and debug.traceback and string.gsub(debug.traceback('', 2) or '', '[\r\n]+', ' | ') or '<unavailable>'
            CS.UnityEngine.Debug.LogWarning(string.format(
              '[BBHost-Guard] SceneLogic.%s skipped invalid functional_npc npc_id=%s source=%s',
              tostring(method_name_capture), tostring(npc_id), tostring(source)))
            return nil
          end
        end
        return orig(...)
      end
    end
  end
  local mt = getmetatable(m)
  if type(mt) == 'table' and type(mt.__index) == 'table' then
    _bb_guard_scene_logic_npc(mt.__index)
  end
end

local function _bb_guard_scene_tp_point(m)
  if type(m) ~= 'table' or m._bb_guarded then return end
  m._bb_guarded = true
  if type(m.set_visible) == 'function' then
    local orig = m.set_visible
    m.set_visible = function(self, ...)
      if not self or not self.v_game_obj then
        return
      end
      return orig(self, ...)
    end
  end
  if type(m._trigger_door) == 'function' then
    local orig_td = m._trigger_door
    m._trigger_door = function(self, is_in, ...)
      local do_log = (self and self._bb_last_td_in ~= is_in)
      if do_log then
        self._bb_last_td_in = is_in
        CS.UnityEngine.Debug.Log(string.format('[BBHost-TPDiag] SceneTpPoint._trigger_door BEFORE idx=%s is_in=%s locked=%s open=%s last=%s',
          tostring(self.v_index), tostring(is_in), tostring(self.v_is_locked), tostring(self.v_is_open), tostring(self.v_last_state)))
      end
      local ok_td, err_td = pcall(orig_td, self, is_in, ...)
      if do_log then
        CS.UnityEngine.Debug.Log(string.format('[BBHost-TPDiag] SceneTpPoint._trigger_door AFTER idx=%s ok=%s err=%s after_last=%s',
          tostring(self and self.v_index), tostring(ok_td), tostring(err_td), tostring(self and self.v_last_state)))
      end
    end
  end
end

local function _bb_guard_uiobject(m)
  if type(m) ~= 'table' or m._bb_guarded then return end
  m._bb_guarded = true
  if type(m.give_back_auto_cache) == 'function' then
    local orig = m.give_back_auto_cache
    m.give_back_auto_cache = function(self, ...)
      if not self or not self.v_auto_cache_list then
        return
      end
      return orig(self, ...)
    end
  end
  local mt = getmetatable(m)
  if type(mt) == 'table' and type(mt.__index) == 'table' then
    _bb_guard_uiobject(mt.__index)
  end
end

_bb_guard_graphic_guide(package and package.loaded and package.loaded['uimodule.graphic_guide.graphic_guide_main'])
-- PC exit popup (Esc on a screen with no back button, shown by PlayerMgr:logout on Windows builds). Two problems on this build:
-- 1) Log Out calls SDKManager:logout() with no callback; with the Hive SDK inactive its confirm popup then does nothing. Without an active SDK login we run the
--    same path PlayerMgr:logout uses on mobile for that case (popup, then logout_game_server -> c2gs_logout and back to the update/title flow).
-- 2) The quit-to-desktop label is baked into the prefab in Chinese and no language table has an English string for it, so it is set here.
-- Kept as a _G field: the guard chunk is close to Lua's 200-local limit.
_G._bb_guard_exit_tip = function(m)
  if type(m) ~= 'table' or m._bb_exit_tip_patched then return end
  m._bb_exit_tip_patched = true
  local orig_load = m.ui_finish_load
  m.ui_finish_load = function(self, ...)
    local r = orig_load and orig_load(self, ...)
    local ok, err = pcall(function()
      local btn = self.v_uicompents and self.v_uicompents.BtnExitToLogin_btn
      if not btn then return end
      self:set_button_listener(btn, function()
        if SDKManager and SDKManager:_check_valid() and SDKManager:had_sdk_login() then
          SDKManager:logout()
          return
        end
        Util.show_notify_popup_message(function()
          if UIMgr then UIMgr:open_default_ui(true) end
          PlayerMgr:logout_game_server()
        end, LanguageMgr:get_code_text('823'), LanguageMgr:get_code_text('138'), LanguageMgr:get_code_text('3'), LanguageMgr:get_code_text('58'), nil, false)
      end)
    end)
    if not ok then CS.UnityEngine.Debug.LogWarning('[BBHost-ExitTip] log out hookup failed: ' .. tostring(err)) end
    return r
  end
  local orig_show = m.ui_on_show
  m.ui_on_show = function(self, ...)
    local r = orig_show and orig_show(self, ...)
    local ok, err = pcall(function()
      local obj = self.v_uiobjects and self.v_uiobjects.BtnExitToDesktop
      local txt = obj and obj:GetComponentInChildren(typeof(CS.UnityEngine.UI.Text))
      if txt then txt.text = 'Quit to Desktop' else CS.UnityEngine.Debug.LogWarning('[BBHost-ExitTip] no Text under BtnExitToDesktop') end
    end)
    if not ok then CS.UnityEngine.Debug.LogWarning('[BBHost-ExitTip] label set failed: ' .. tostring(err)) end
    return r
  end
end
_G._bb_guard_exit_tip(package and package.loaded and package.loaded['uimodule.tip.player_exit_tip'])
-- Escape while the key-rebind prompt is open, or was closed by that same key press, belongs to the prompt: close it and report the key as handled so the game's own
-- Escape handler does not also open the PC exit popup on top of it. In controller mode the prompt only reads pad buttons, so a keyboard Escape would otherwise leave
-- it open with no way out; the pad's Start button also cancels. The key-up that follows the prompt's own close is swallowed for a short while (the seen-at time is
-- refreshed every frame by the last-used-device hook below).
_G._bb_escape_for_rebind_prompt = function()
  local ok, ui = pcall(function() return UIMgr:try_get_visible_ui('ui_input_listener') end)
  local now = CS.UnityEngine.Time.realtimeSinceStartup
  if ok and ui then
    pcall(function() ui:ui_hide() end)
    _G._bb_rebind_seen_at = now
    return true
  end
  return _G._bb_rebind_seen_at ~= nil and now - _G._bb_rebind_seen_at < 0.6
end
-- The patch decides pad mode as ""pad connected and not SDKManager:is_support_key_mouse()"", which suits a phone but leaves a PC (keyboard always present) in
-- keyboard mode. Here pad mode means ""pad connected and the pad was the last device used"": pad input switches the hints / rebind page to controller, keyboard or
-- mouse input switches them back, and unplugging the pad returns to keyboard. Every consumer already asks InputMgr:is_pad_mode(), so only that decision changes.
-- Keyboard activity uses typed characters, mouse buttons / movement and a few non-character keys, not Input.anyKeyDown, which also fires for joystick buttons.
-- Kept as a _G field: the guard chunk is close to Lua's 200-local limit.
_G._bb_hook_last_input = function(m)
  if type(m) ~= 'table' or m._bb_last_input_hooked then return end
  if type(m.gamepad_update) ~= 'function' or type(m.is_pad_mode) ~= 'function' then return end
  m._bb_last_input_hooked = true
  local CSInput = CS.UnityEngine.Input
  local KeyCode = CS.UnityEngine.KeyCode
  local keys = {}
  for _, name in ipairs({'Escape', 'Space', 'Return', 'Tab', 'Backspace', 'LeftShift', 'RightShift', 'LeftControl', 'RightControl', 'LeftAlt', 'RightAlt',
    'UpArrow', 'DownArrow', 'LeftArrow', 'RightArrow', 'F1', 'F2', 'F3', 'F4', 'F5', 'F6', 'F7', 'F8', 'F9', 'F10', 'F11', 'F12'}) do
    local ok, key = pcall(function() return KeyCode[name] end)
    if ok and key ~= nil then keys[#keys + 1] = {name = name, key = key} end
  end
  local function pad_active(self)
    local prev = self.v_pad_prev
    if type(prev) == 'table' then
      for _, down in pairs(prev) do
        if down == true then return true end
      end
    end
    local g = CS.UnityEngine.InputSystem.Gamepad.current
    if not g then return false end
    local ls = g.leftStick:ReadValue()
    local rs = g.rightStick:ReadValue()
    return (ls.x * ls.x + ls.y * ls.y) > 0.25 or (rs.x * rs.x + rs.y * rs.y) > 0.25
  end
  -- Keyboard or mouse evidence for the last-used-device rule. In menus the mouse and Escape are ignored: the virtual mouse (below) produces both, and a physical mouse
  -- must not flip the mode there either, or a pad button could never be rebound after clicking its row.
  local function keyboard_mouse_active(menu)
    if CSInput.inputString ~= '' then return 'typed ' .. CSInput.inputString end
    if not menu then
      for i = 0, 2 do
        if CSInput.GetMouseButtonDown(i) then return 'mouse button ' .. i end
      end
      local moved = math.abs(CSInput.GetAxis('Mouse X')) + math.abs(CSInput.GetAxis('Mouse Y'))
      if moved >= 0.2 then return 'mouse moved ' .. moved end
    end
    for i = 1, #keys do
      local k = keys[i]
      if not (menu and k.name == 'Escape') and CSInput.GetKeyDown(k.key) then return 'key ' .. k.name end
    end
    return nil
  end
  -- True when the pad should drive a mouse instead of the character: the game is paused, the character cannot be controlled (menus, story, login) or a full-screen
  -- page is open. These are the same signals the CE pad code uses to stop steering the character and camera. Second result names the reason, for the log.
  local function menu_context()
    local ok, res, reason = pcall(function()
      if UIMgr and UIMgr.try_get_visible_ui and UIMgr:try_get_visible_ui('uilogin') then return true, 'login' end
      if not SceneMgr then return true, 'no scene manager' end
      if SceneMgr.get_game_pause and SceneMgr:get_game_pause() then return true, 'paused' end
      if not (SceneMgr.is_can_controlled and SceneMgr:is_can_controlled()) then return true, 'not controllable' end
      if UIMgr and UIMgr.has_opening_fullscreen_ui and UIMgr:has_opening_fullscreen_ui() then return true, 'full-screen page' end
      return false, 'in control'
    end)
    if not ok then return false, 'error' end
    return res, reason
  end
  -- True while the rebind prompt is capturing a button; the pad's South button must then reach the prompt, not become a mouse click.
  local function listener_open()
    local ok, ui = pcall(function() return UIMgr:try_get_visible_ui('ui_input_listener') end)
    return ok and ui and true or false
  end
  -- Switches the shim's gamepad-driven virtual mouse; logs each change once. A failed call is reported once and not retried. The call goes through Gamepad.BBSetMenuMouse,
  -- a method the stub patcher adds to the Gamepad type: xLua resolves Gamepad (the CE pad code uses it) but could not find the shim's own type by name.
  local function set_menu_mouse(self, want, reason)
    if self.v_bb_menu_mouse == want or self.v_bb_menu_mouse_failed then return end
    local ok, err = pcall(function() CS.UnityEngine.InputSystem.Gamepad.BBSetMenuMouse(want) end)
    if not ok then
      self.v_bb_menu_mouse_failed = true
      CS.UnityEngine.Debug.LogWarning('[BBHost-InputMode] virtual mouse unavailable: ' .. tostring(err))
      return
    end
    self.v_bb_menu_mouse = want
    CS.UnityEngine.Debug.Log('[BBHost-InputMode] virtual mouse: ' .. (want and 'on' or 'off') .. ' (' .. tostring(reason) .. ')')
  end  -- Keyboard and controller bindings share one saved slot per button (button_dodge, ...), which suits a phone where the mode never changes but not a PC where it
  -- flips live: a controller button recorded in pad mode would show up as a keyboard binding. So each mode keeps its own set of bindings and the slot always holds the
  -- set of the active mode. The sets live in their own LocalStorage key (bb_button_sets, per player), NOT in the game's settings table: BattleSettingMgr:check_old_setting
  -- treats any key it does not know as an old save and resets ALL local settings (graphics included) at the next load. The slot's mode is read from its contents
  -- (a pad id means pad mode). Sets that older builds kept inside the settings table are migrated into the store and removed from the table.
  -- The movement keys are hidden in pad mode and never hold pad ids, so they are not swapped.
  local button_keys_cache = nil
  local function swapped_keys()
    if button_keys_cache then return button_keys_cache.keys, button_keys_cache.hidden, button_keys_cache.cfg end
    local out, hidden = {}, {}
    local ok, cfg = pcall(require, 'uimodule.battle_setting.battle_setting_cfg')
    if ok and type(cfg) == 'table' and type(cfg.BTNNAME_INFO) == 'table' then
      for _, t in pairs(cfg.BTNNAME_INFO) do
        if m.PAD_HIDDEN[t.key] then hidden[#hidden + 1] = t.key else out[#out + 1] = t.key end
      end
      button_keys_cache = {keys = out, hidden = hidden, cfg = cfg}
      return out, hidden, cfg
    end
    return out, hidden, nil
  end
  -- True when the game replaced its settings table (login, cancel) since the bindings were last checked, so the slot has to be looked at again.
  local function info_changed(self)
    local info = BattleSettingMgr and BattleSettingMgr.v_local_setting_info
    return type(info) == 'table' and info ~= self.v_bb_synced_info
  end
  local function sync_buttons(self, want)
    local mgr = BattleSettingMgr
    local info = mgr and mgr.v_local_setting_info
    if type(info) ~= 'table' then return end
    local legacy = info.bb_button_sets
    info.bb_buttons_mode = nil
    info.bb_button_sets = nil
    local keys, hidden, cfg = swapped_keys()
    if #keys == 0 or Global == nil or Global.player_uuid == nil then return end
    local cur = 'kb'
    for _, k in ipairs(keys) do
      if m.PAD_SPEC[info[k]] then cur = 'pad' break end
    end
    local all_ok, all = pcall(function() return LocalStorage:load_table('bb_button_sets') end)
    if not all_ok or type(all) ~= 'table' then all = {} end
    local uid = tostring(Global.player_uuid)
    local mine = all[uid]
    if type(mine) ~= 'table' then mine = {} all[uid] = mine end
    local dirty = false
    if type(legacy) == 'table' then
      for _, md in ipairs({'kb', 'pad'}) do
        if mine[md] == nil and type(legacy[md]) == 'table' then mine[md] = legacy[md] dirty = true end
      end
    end
    if cur ~= want then
      local stashed = {}
      for _, k in ipairs(keys) do stashed[k] = info[k] end
      mine[cur] = stashed
      local target = mine[want]
      if type(target) == 'table' then
        for _, k in ipairs(keys) do
          if target[k] ~= nil then info[k] = target[k] end
        end
      elseif want == 'kb' then
        local keep = {gpg_button_show = info.gpg_button_show}
        for _, k in ipairs(hidden) do keep[k] = info[k] end
        mgr:reset_local_setting_info_to_default(false, cfg.PageTag.PCTouch)
        for k, v in pairs(keep) do info[k] = v end
      else
        for _, k in ipairs(keys) do info[k] = m.PAD_DEFAULT[k] or info[k] end
      end
      dirty = true
      CS.UnityEngine.Debug.Log('[BBHost-InputMode] button set: ' .. cur .. ' -> ' .. want)
    end
    if dirty then pcall(function() LocalStorage:save_table('bb_button_sets', all) end) end
    self.v_bb_synced_info = info
    if cur ~= want then
      if want == 'kb' then mgr:init_keyboard_setting() else m:pad_invalidate() end
    end
  end  -- True while a rebind is in progress (the key-capture prompt, or the confirmation shown when the key is already taken); the mode must not flip then.
  local function recording_busy()
    for _, name in ipairs({'ui_input_listener', 'uinotice_tips'}) do
      local ok, ui = pcall(function() return UIMgr:try_get_visible_ui(name) end)
      if ok and ui then return true end
    end
    return false
  end
  -- Refuses to store a keyboard code while in pad mode or a pad id while in keyboard mode (the confirmation popup can finish after the mode changed).
  local function install_set_guard(self)
    local mgr = BattleSettingMgr
    if self._bb_set_guarded or not mgr or type(mgr.set_gpg_custom_button) ~= 'function' then return end
    self._bb_set_guarded = true
    local orig_set = mgr.set_gpg_custom_button
    mgr.set_gpg_custom_button = function(this, btn_key, code)
      if code ~= 0 and not m.PAD_HIDDEN[btn_key] and (m.PAD_SPEC[code] ~= nil) ~= (m:is_pad_mode() == true) then
        CS.UnityEngine.Debug.LogWarning('[BBHost-InputMode] ignored a binding from the other device: ' .. tostring(btn_key) .. ' = ' .. tostring(code))
        return
      end
      return orig_set(this, btn_key, code)
    end
  end  m.is_pad_mode = function(self)
    return self.v_pad_connected == true and self.v_bb_last_device == 'pad'
  end
  local orig_update = m.gamepad_update
  m.gamepad_update = function(self, ...)
    local r = orig_update(self, ...)
    local ok, err = pcall(function()
      local was = self.v_bb_last_device
      local menu = menu_context()
      local now = was or 'kb'
      local why = nil
      if not self.v_pad_connected then
        now = 'kb'
        why = 'no pad'
      elseif pad_active(self) then
        now = 'pad'
        why = 'pad input'
      else
        local k = keyboard_mouse_active(menu)
        if k then
          now = 'kb'
          why = k
        end
      end
      local busy = false
      if now ~= was or info_changed(self) then busy = recording_busy() end
      if busy then return end
      install_set_guard(self)
      if now == was and info_changed(self) then sync_buttons(self, now) end
      if now ~= was then
        self.v_bb_last_device = now
        CS.UnityEngine.Debug.Log('[BBHost-InputMode] last used device: ' .. now .. ' (' .. tostring(why) .. ')')
        sync_buttons(self, now)
        if was ~= nil then
          MsgGame:mq_publish2(Const.MSG_UPDATE_INPUT_SETTING)
          -- The settings page builds its button labels once when it opens and does not listen for the message above, so an open page is refreshed directly.
          local page_ok, page = pcall(function() return UIMgr:try_get_visible_ui('battle_setting') end)
          if page_ok and page and type(page.refresh_gpg_page) == 'function' then page:refresh_gpg_page(true) end
        end
      end
    end)
    pcall(function()
      local menu, reason = menu_context()
      local prompt_open = listener_open()
      if prompt_open then _G._bb_rebind_seen_at = CS.UnityEngine.Time.realtimeSinceStartup end
      set_menu_mouse(self, menu and self.v_pad_connected == true and self.v_bb_last_device == 'pad' and not prompt_open, reason)
    end)
    if not ok and not self.v_bb_mode_failed then
      self.v_bb_mode_failed = true
      CS.UnityEngine.Debug.LogWarning('[BBHost-InputMode] device detection failed: ' .. tostring(err))
    end
    return r
  end
end
_bb_guard_ui_finger_guide(package and package.loaded and package.loaded['uimodule.guide.ui_finger_guide'])
_bb_guard_battle_setting(package and package.loaded and package.loaded['uimodule.battle_setting.battle_setting_main'])
_bb_guard_fight_ui(package and package.loaded and package.loaded['uimodule.fight.fight'])
_bb_guard_input_mgr(package and package.loaded and package.loaded['manager.input.input_mgr'])
_G._bb_hook_last_input(package and package.loaded and package.loaded['manager.input.input_mgr'])
_bb_guard_battle_setting_mgr(package and package.loaded and package.loaded['gamelogic.battle_setting.battle_setting_mgr'])
_bb_guard_login_ui(package and package.loaded and package.loaded['uimodule.login.login'])
_bb_guard_climbing_tower(package and package.loaded and (package.loaded['uimodule.climbing_tower.ui_climbing_tower_main'] or package.loaded['uimodule/climbing_tower/ui_climbing_tower_main']))
_bb_guard_functional_npc_mgr(package and package.loaded and (package.loaded['gamelogic.functional_npc.functional_npc_mgr'] or package.loaded['gamelogic/functional_npc/functional_npc_mgr']))
_bb_guard_functional_npc_mgr(FunctionalNpcMgr or (Global and Global.functional_npc_mgr))
_bb_guard_chapter_detail_ui(package and package.loaded and (package.loaded['uimodule.chapter.chapter_detail.ui_chapter_detail'] or package.loaded['uimodule/chapter/chapter_detail/ui_chapter_detail']))
_bb_guard_chapter_detail_info(package and package.loaded and (package.loaded['uimodule.chapter.chapter_detail.ui_chapter_detail_info'] or package.loaded['uimodule/chapter/chapter_detail/ui_chapter_detail_info']))
_bb_guard_scene_logic_npc(package and package.loaded and (package.loaded['manager.scene.scene_logic'] or package.loaded['manager/scene/scene_logic']))
_bb_guard_scene_tp_point(package and package.loaded and (package.loaded['manager.scene.scene_tp_point'] or package.loaded['manager/scene/scene_tp_point']))
_bb_guard_uiobject(package and package.loaded and (package.loaded['ui.uiobject'] or package.loaded['ui/uiobject']))
if package and type(package.loaded) == 'table' then
  pcall(function()
    for k, v in pairs(package.loaded) do
      if type(v) == 'table' and type(rawget(v, 'give_back_auto_cache')) == 'function' then
        _bb_guard_uiobject(v)
      end
    end
  end)
end
_G._bb_trigger_fight_npc_interact = function()
  local fight_npc = nil
  local btn = nil
  pcall(function()
    if UIMgr and UIMgr.try_get_visible_ui then
      local fui = UIMgr:try_get_visible_ui('fight')
      if fui and type(fui.v_panels) == 'table' then
        for _, p in pairs(fui.v_panels) do
          if type(p) == 'table' and p._on_trigger_npc and p.check_interact_btn_show then
            fight_npc = p
            break
          end
        end
      end
      if not fight_npc then fight_npc = UIMgr:try_get_visible_ui('fight_npc') end
    end
    if fight_npc and fight_npc.v_fight_components then
      btn = fight_npc.v_fight_components.Btn_Interact_btn
    end
  end)
  if not fight_npc or not btn or not btn.gameObject or not btn.gameObject.activeSelf then
    return false, 'no_active_btn', false, false
  end
  pcall(function()
    btn.interactable = true
    local img = btn.gameObject:GetComponent(typeof(CS.UnityEngine.UI.Image))
    if not img then
      img = btn.gameObject:AddComponent(typeof(CS.UnityEngine.UI.Image))
      img.color = CS.UnityEngine.Color(0, 0, 0, 0)
    end
    img.raycastTarget = true
  end)
  local has_click = false
  local has_lp = false
  local ok = false
  local err = ''
  if Global and Global.listener_mgr and Global.listener_mgr.get_listener then
    local okc, click_cb = pcall(function() return Global.listener_mgr:get_listener(fight_npc.v_object, btn.onClick) end)
    if okc and type(click_cb) == 'function' then
      has_click = true
      local oki, erri = pcall(click_cb)
      ok = oki
      if not oki then err = tostring(erri) end
      return ok, err, has_click, has_lp
    end
    if CS.Game and CS.Game.PointListener then
      local okl, lp_cb = pcall(function()
        local pl = CS.Game.PointListener.Get(btn.gameObject, true)
        if not pl then return nil end
        return Global.listener_mgr:get_listener(btn.gameObject, pl.onLongPress)
            or Global.listener_mgr:get_listener(btn.gameObject, pl.onDown)
      end)
      if okl and type(lp_cb) == 'function' then
        has_lp = true
        local oki, erri = pcall(lp_cb)
        ok = oki
        if not oki then err = tostring(erri) end
        return ok, err, has_click, has_lp
      end
    end
  end
  if fight_npc.on_input_code_down and Config and Config.INPUT_CODE then
    local oki, erri = pcall(fight_npc.on_input_code_down, fight_npc, { mm_x = Config.INPUT_CODE.INPUT_INTERACT })
    ok = oki
    if not oki then err = tostring(erri) end
  end
  return ok, err, has_click, has_lp
end

_G._bb_get_interact_btn_screen_pos = function()
  local sx, sy, act = -1, -1, false
  pcall(function()
    if UIMgr and UIMgr.try_get_visible_ui then
      local fui = UIMgr:try_get_visible_ui('fight')
      local fight_npc = nil
      if fui and type(fui.v_panels) == 'table' then
        for _, p in pairs(fui.v_panels) do
          if type(p) == 'table' and p._on_trigger_npc and p.check_interact_btn_show then fight_npc = p; break end
        end
      end
      if not fight_npc then fight_npc = UIMgr:try_get_visible_ui('fight_npc') end
      local btn = fight_npc and fight_npc.v_fight_components and fight_npc.v_fight_components.Btn_Interact_btn
      if btn and btn.gameObject and btn.gameObject.activeInHierarchy then
        act = true
        local rt = btn.gameObject:GetComponent(typeof(CS.UnityEngine.RectTransform))
        local uicam = UIMgr.get_world_camera and UIMgr:get_world_camera()
        if rt then
          local sp = CS.UnityEngine.RectTransformUtility.WorldToScreenPoint(uicam, rt.position)
          sx, sy = sp.x, sp.y
        end
      end
    end
  end)
  return act, sx, sy
end

_G._bb_dump_prologue_npc_diag = function(sl, npc, uuid)
  pcall(function()
    local dparts = {}
    if type(npc) == 'table' then
      table.insert(dparts, 'npc.v_npc_id=' .. tostring(npc.v_npc_id))
      table.insert(dparts, 'npc.uuid=' .. tostring(npc.uuid))
      if type(npc.data) == 'table' then
        for k, v in pairs(npc.data) do
          if k == 'npc_cfg' and type(v) == 'table' then
            table.insert(dparts, string.format('npc_cfg={Id=%s,Type=%s,ShowType=%s,Name=%s}', tostring(v.Id), tostring(v.Type), tostring(v.ShowType), tostring(v.Name)))
          elseif type(v) ~= 'table' and type(v) ~= 'function' then
            table.insert(dparts, 'data.' .. tostring(k) .. '=' .. tostring(v))
          end
        end
      end
    end
    CS.UnityEngine.Debug.Log('[BBHost-PrologueAutoInteract] NpcDump uuid=' .. tostring(uuid) .. ' ' .. table.concat(dparts, ', '))
    local runner = (sl.get_scene_logic_runner and sl:get_scene_logic_runner()) or (SceneMgr.get_scene_logic_runner and SceneMgr:get_scene_logic_runner())
    for _, evType in ipairs({6, 16}) do
      local cfg = runner and runner.GetEventCfg and runner:GetEventCfg(evType)
      if type(cfg) == 'table' then
        for ei, ev in ipairs(cfg) do
          if type(ev) == 'table' then
            local cas = {}
            if type(ev.ConditionActions) == 'table' then
              for ci, ca in ipairs(ev.ConditionActions) do
                if type(ca) == 'table' then
                  local acts = {}
                  if type(ca.Actions) == 'table' then
                    for _, a in ipairs(ca.Actions) do
                      if type(a) == 'table' then table.insert(acts, 'T' .. tostring(a.Type)) end
                    end
                  end
                  table.insert(cas, string.format('#%d{NPCId=%s,Cond=%s,Fin=%s,Acts=[%s]}',
                    ci, tostring(ca.NPCId), tostring(ca.ConditionVariable), tostring(ca.FinishMarkVariable), table.concat(acts, ',')))
                end
              end
            end
            CS.UnityEngine.Debug.Log(string.format('[BBHost-PrologueAutoInteract] EventCfg(%d)[%d] evCond=%s cas=[%s]',
              evType, ei, tostring(ev.ConditionVariable), table.concat(cas, '; ')))
          end
        end
      end
    end
  end)
end

_G._bb_check_prologue_auto_interact = function()
  if not (_G._bb_is_prologue_active and _G._bb_is_prologue_active()) then
    _G._bb_prologue_interacted = nil
    _G._bb_prologue_zoom = nil
    _G._bb_prologue_logged = nil
    return
  end
  if not _G._bb_prologue_logged then
    _G._bb_prologue_logged = true
    CS.UnityEngine.Debug.Log('[BBHost-Prologue] _bb_is_prologue_active()=true (3D View enabled, prologue zoom lock only; auto-interact disabled)')
  end
  -- Auto-interact disabled in prologue.
  return
end
local _bb_combat_pack = table.pack or function(...) return { n = select('#', ...), ... } end
local _bb_combat_unpack = table.unpack or unpack
local function _bb_guard_magic_mgr(m)
  if type(m) ~= 'table' or rawget(m, '_bb_combat_removal_guarded') then return end
  local update = rawget(m, '_update_remove_magics')
  local remove = rawget(m, 'remove_magics_by_skill_id')
  if type(update) ~= 'function' or type(remove) ~= 'function' then return end
  rawset(m, '_bb_combat_removal_guarded', true)
  m.remove_magics_by_skill_id = function(self, ...)
    if type(self) == 'table' and rawget(self, '_bb_combat_remove_active') then
      local queue = rawget(self, '_bb_combat_remove_queue') or {}
      rawset(self, '_bb_combat_remove_queue', queue)
      table.insert(queue, _bb_combat_pack(...))
      return
    end
    return remove(self, ...)
  end
  m._update_remove_magics = function(self, ...)
    if type(self) ~= 'table' or rawget(self, '_bb_combat_remove_active') then
      return update(self, ...)
    end
    rawset(self, '_bb_combat_remove_active', true)
    local result = _bb_combat_pack(pcall(update, self, ...))
    rawset(self, '_bb_combat_remove_active', nil)
    local queue = rawget(self, '_bb_combat_remove_queue')
    rawset(self, '_bb_combat_remove_queue', nil)
    if queue then
      for _, args in ipairs(queue) do
        local ok, err = pcall(remove, self, _bb_combat_unpack(args, 1, args.n))
        if not ok then
          CS.UnityEngine.Debug.LogWarning('[BBHost-Combat] Deferred magic removal failed: ' .. tostring(err))
        end
      end
    end
    if not result[1] then
      local err = tostring(result[2])
      if string.find(err, [[invalid key to 'next']], 1, true) then
        if not rawget(m, '_bb_combat_next_error_logged') then
          rawset(m, '_bb_combat_next_error_logged', true)
          CS.UnityEngine.Debug.LogWarning('[BBHost-Combat] Recovered invalid magic-removal iterator: ' .. err)
        end
        return
      end
      error(result[2], 0)
    end
    return _bb_combat_unpack(result, 2, result.n)
  end
end
local function _bb_guard_scene_collider(m)
  if type(m) ~= 'table' or rawget(m, '_bb_combat_collider_guarded') then return end
  local update = rawget(m, '_update_collider')
  if type(update) ~= 'function' then return end
  rawset(m, '_bb_combat_collider_guarded', true)
  m._update_collider = function(self, ...)
    local result = _bb_combat_pack(pcall(update, self, ...))
    if result[1] then return _bb_combat_unpack(result, 2, result.n) end
    local err = tostring(result[2])
    if string.find(err, 'nil value', 1, true) and string.find(err, [[local 'info']], 1, true) then
      if not rawget(m, '_bb_combat_collider_error_logged') then
        rawset(m, '_bb_combat_collider_error_logged', true)
        CS.UnityEngine.Debug.LogWarning('[BBHost-Combat] Skipped stale collider entry: ' .. err)
      end
      return
    end
    error(result[2], 0)
  end
end
local function _bb_guard_combat_module(modname, m)
  _bb_guard_magic_mgr(m)
  _bb_guard_scene_collider(m)
end
if package and type(package.loaded) == 'table' then
  pcall(function()
    for _, loaded in pairs(package.loaded) do
      pcall(_bb_guard_combat_module, nil, loaded)
    end
  end)
end
_bb_guard_level_end_diag(nil, nil)
if not _G._bb_req_guarded and _G.require then
  _G._bb_req_guarded = true
  local orig_req = _G.require
  _G.require = function(modname)
    local res = orig_req(modname)
    pcall(_bb_guard_combat_module, modname, res)
    if modname == 'uimodule.graphic_guide.graphic_guide_main' then
      _bb_guard_graphic_guide(res)
    elseif modname == 'uimodule.guide.ui_finger_guide' then
      _bb_guard_ui_finger_guide(res)
    elseif modname == 'uimodule.battle_setting.battle_setting_main' then
      _bb_guard_battle_setting(res)
    elseif modname == 'uimodule.fight.fight' then
      _bb_guard_fight_ui(res)
    elseif modname == 'manager.input.input_mgr' then
      _bb_guard_input_mgr(res)
      _G._bb_hook_last_input(res)
    elseif modname == 'gamelogic.battle_setting.battle_setting_mgr' then
      _bb_guard_battle_setting_mgr(res)
    elseif modname == 'uimodule.login.login' then
      _bb_guard_login_ui(res)
    elseif modname == 'uimodule.climbing_tower.ui_climbing_tower_main' or modname == 'uimodule/climbing_tower/ui_climbing_tower_main' then
      _bb_guard_climbing_tower(res)
    elseif modname == 'gamelogic.functional_npc.functional_npc_mgr' or modname == 'gamelogic/functional_npc/functional_npc_mgr' then
      _bb_guard_functional_npc_mgr(res)
    elseif modname == 'uimodule.chapter.chapter_detail.ui_chapter_detail' or modname == 'uimodule/chapter/chapter_detail/ui_chapter_detail' then
      _bb_guard_chapter_detail_ui(res)
    elseif modname == 'uimodule.chapter.chapter_detail.ui_chapter_detail_info' or modname == 'uimodule/chapter/chapter_detail/ui_chapter_detail_info' then
      _bb_guard_chapter_detail_info(res)
    elseif modname == 'uimodule.tip.player_exit_tip' then
      _G._bb_guard_exit_tip(res)
    elseif modname == 'manager.scene.scene_tp_point' or modname == 'manager/scene/scene_tp_point' then
      _bb_guard_scene_tp_point(res)
    elseif modname == 'ui.uiobject' or modname == 'ui/uiobject' then
      _bb_guard_uiobject(res)
    end
    if type(res) == 'table' and type(rawget(res, 'give_back_auto_cache')) == 'function' then
      _bb_guard_uiobject(res)
    end
    if modname == 'manager.scene.scene_logic' or modname == 'manager/scene/scene_logic' then
      _bb_guard_scene_logic_npc(res)
    end
    _bb_guard_level_end_diag(modname, res)
    return res
  end
end
_G._bb_host_injected = true
return doneGuide
";
            var waitFast = new WaitForSecondsRealtime(0.25f);
            var waitSlow = new WaitForSecondsRealtime(1.0f);
            object injectedEnv = null;
            bool diagStarted = false;
            while (true)
            {
                yield return (injectedEnv != null ? waitSlow : waitFast);
                try
                {
                    var lsType = Type.GetType("Game.LuaService, Assembly-CSharp");
                    if (lsType == null) continue;
                    var instProp = lsType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                    var inst = instProp?.GetValue(null);
                    if (inst == null) { injectedEnv = null; _luaEnv = null; continue; }
                    var luaProp = lsType.GetProperty("Lua", BindingFlags.Public | BindingFlags.Instance);
                    var luaEnv = luaProp?.GetValue(inst);
                    if (luaEnv == null) { injectedEnv = null; _luaEnv = null; continue; }
                    MethodInfo doStr = null;
                    foreach (var m in luaEnv.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name == "DoString" && m.GetParameters().Length == 3 && m.GetParameters()[0].ParameterType == typeof(string))
                        {
                            doStr = m;
                            break;
                        }
                    }
                    if (doStr == null) continue;
                    bool needsInject = !ReferenceEquals(luaEnv, injectedEnv);
                    if (!needsInject)
                    {
                        try
                        {
                            var chk = doStr.Invoke(luaEnv, new object[] { "return _G._bb_host_injected == true", "BBHostChk", null }) as object[];
                            if (chk == null || chk.Length == 0 || !(chk[0] is bool cb) || !cb) needsInject = true;
                        }
                        catch { needsInject = true; }
                    }
                    if (!needsInject) continue;
                    _luaEnv = luaEnv;
                    _doStr = doStr;
                    var ret = doStr.Invoke(luaEnv, new object[] { luaGuard, "BBHostGuideGuard", null }) as object[];
                    if (ret != null && ret.Length > 0 && ret[0] is bool b && b)
                    {
                        bool isReinject = (injectedEnv != null);
                        injectedEnv = luaEnv;
                        Debug.Log(isReinject
                            ? "[BBHost] Re-injected Lua hooks into new LuaEnv after soft-restart/reconnect."
                            : "[BBHost] Guarded GuideMgr.recove_guide against nil guide_step.");
                        if (!diagStarted)
                        {
                            diagStarted = true;
                            StartCoroutine(DiagLoadSceneRoutine());
                        }
                    }
                }
                catch (Exception ex) { injectedEnv = null; Debug.LogWarning("[BBHost] LuaGuard inject err: " + ex.Message); }
            }
        }

        private System.Collections.IEnumerator DiagLoadSceneRoutine()
        {
            const string luaDiag = @"
if Global and Global.gamemode and Global.gamemode:gmode_is_loadscene() then
  local gm = Global.gamemode.v_cur_mode
  local sl = SceneLoader
  local abm = AssetBundleMgr
  return string.format('task=%s prog=%s/%s preload=%s sl_loading=%s stage=%s deps=%s/%s ab_loading=%s asset_loading=%s',
    tostring(gm and gm.v_cur_task_idx),
    tostring(gm and gm.v_cur_progress),
    tostring(gm and gm.v_sum_progress),
    tostring(gm and gm.v_need_preload_res),
    tostring(sl and sl.v_scene_loading),
    tostring(sl and sl.v_scene_loading_stage),
    tostring(sl and sl.v_loaded_scene_dep_count),
    tostring(sl and sl.v_scene_deps_count),
    tostring(abm and abm.v_loading_bundle_count),
    tostring(abm and abm.v_loading_asset_count))
end
return ''
";
            var wait = new WaitForSecondsRealtime(2.0f);
            string last = "";
            while (true)
            {
                yield return wait;
                try
                {
                    if (_luaEnv == null || _doStr == null) continue;
                    var ret = _doStr.Invoke(_luaEnv, new object[] { luaDiag, "BBHostLoadDiag", null }) as object[];
                    if (ret != null && ret.Length > 0 && ret[0] is string s && !string.IsNullOrEmpty(s))
                    {
                        if (s != last)
                        {
                            last = s;
                            Debug.Log("[BBHost-LoadSceneDiag] " + s);
                        }
                    }
                    else
                    {
                        last = "";
                    }
                }
                catch { }
            }
        }

        private object _luaEnv = null;
        private MethodInfo _doStr = null;
        private bool _actionCamLocked = false;
        private bool _freeViewPanning = false;
        private bool _mb1AttackHeld = false;
        private bool _hasFocus = true;
        private int _skipDeltaFrames = 0;
        private int _pendingRelockFrames = 0;
        private int _postLockEnforceFrames = 0;
        private int _autoRelockHoldFrames = 0;
        private bool _pendingTransitionDiag = false;
        private float _transitionDiagTimer = 0f;
        private float _transitionDiagAccum = 0f;
        private bool _wasCutsceneBlocked = false;
        private string _lastCutsceneBlockReason = "";
        private float _postCutsceneCheckTimer = 0f;
        private float _fightEndPollTimer = 0.25f;
        private static float _sensX = 1.0f;
        private static float _sensY = 1.0f;
        private static float _zoomPinch = 5.2f;
        private static bool _prefsLoaded = false;

        public static void Set3DSensitivity(float x, float y)
        {
            _sensX = Mathf.Clamp(x, 0.1f, 3.0f);
            _sensY = Mathf.Clamp(y, 0.1f, 3.0f);
        }

        private void LogCutsceneExitDiag(string prevReason)
        {
            string luaDiag = "";
            try
            {
                var r = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_cutscene_exit_diag and _G._bb_cutscene_exit_diag() or ''", "BBCutsceneDiag", null }) as object[];
                if (r != null && r.Length > 0 && r[0] is string s) luaDiag = s;
            }
            catch { }
            var sb = new System.Text.StringBuilder();
            foreach (var cam in Camera.allCameras)
            {
                if (cam == null) continue;
                string rt = cam.targetTexture != null ? cam.targetTexture.name : "null";
                sb.AppendFormat("{0}(en={1},d={2:F1},mask=0x{3:X},rt={4}) ", cam.name, cam.enabled, cam.depth, cam.cullingMask, rt);
            }
            Debug.Log($"[BBHost-CutsceneDiag] Returned to fight from '{prevReason}': {luaDiag} | Cams=[{sb.ToString().TrimEnd()}]");
        }
        private int _displayEnforceCounter = 0;
        private int _pendingStyleFrames = 0;
        private string _lastBlockReason = "";
        private bool _loggedCursorOverride = false;

        private void ApplyBorderlessWin32Style(IntPtr hwnd, int natW, int natH)
        {
            if (hwnd == IntPtr.Zero) return;
            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style = (style & ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_BORDER | WS_DLGFRAME)) | WS_POPUP | WS_VISIBLE;
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            exStyle &= ~(WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE | WS_EX_DLGMODALFRAME);
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, natW, natH + 1, SWP_FRAMECHANGED | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);
        }

        public void ApplyDisplayModeFromPrefs()
        {
            int mode = PlayerPrefs.GetInt("BB_DisplayMode", 0); // 0=Borderless (default), 1=Windowed
            int natW = Display.main.systemWidth;
            int natH = Display.main.systemHeight;
            IntPtr hwnd = GetGameHwnd();
            if (hwnd != IntPtr.Zero) SetWindowText(hwnd, "Monolith");
            if (mode == 1)
            {
                _pendingStyleFrames = 0;
                int w = Mathf.Clamp(PlayerPrefs.GetInt("BB_WinResW", 1600), 640, natW);
                int h = Mathf.Clamp(PlayerPrefs.GetInt("BB_WinResH", 900), 480, natH);
                Screen.SetResolution(w, h, FullScreenMode.Windowed);
                if (hwnd != IntPtr.Zero)
                {
                    long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                    style = (style & ~WS_POPUP) | WS_OVERLAPPEDWINDOW | WS_VISIBLE;
                    SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
                    int x = Mathf.Max(0, (natW - w) / 2);
                    int y = Mathf.Max(0, (natH - h) / 2);
                    SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                SyncCursorModeForDisplay();
                Debug.Log($"[BBHost-Display] Mode -> Windowed ({w}x{h})");
            }
            else
            {
                Screen.SetResolution(natW, natH, FullScreenMode.Windowed);
                ApplyBorderlessWin32Style(hwnd, natW, natH);
                _pendingStyleFrames = 2;
                SyncCursorModeForDisplay();
                Debug.Log($"[BBHost-Display] Mode -> Borderless ({natW}x{natH}, ForceSoftware cursor)");
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            _hasFocus = hasFocus;
            if (!hasFocus)
            {
                ReleaseMb1AttackIfHeld();
                if (_actionCamLocked)
                {
                    _actionCamLocked = false;
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    Input.simulateMouseWithTouches = true;
                    SyncCursorModeForDisplay();
                    Debug.Log("[BBHost-3DView] Unlocked cursor (OnApplicationFocus false / Overlay)");
                }
            }
            else
            {
                SyncCursorModeForDisplay();
            }
        }

        private void ReleaseMb1AttackIfHeld()
        {
            if (_mb1AttackHeld)
            {
                _mb1AttackHeld = false;
                try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_basic_attack_up then _G._bb_basic_attack_up() end", "BBMB1UpSafe", null }); } catch { }
            }
        }

        private void EnforceDisplayModeIfReverted()
        {
            int mode = PlayerPrefs.GetInt("BB_DisplayMode", 0);
            int natW = Display.main.systemWidth;
            int natH = Display.main.systemHeight;
            if (_pendingStyleFrames > 0)
            {
                _pendingStyleFrames--;
                if (mode == 0)
                {
                    ApplyBorderlessWin32Style(GetGameHwnd(), natW, natH);
                }
            }
            if (++_displayEnforceCounter < 30) return;
            _displayEnforceCounter = 0;
            if (mode == 1)
            {
                int w = Mathf.Clamp(PlayerPrefs.GetInt("BB_WinResW", 1600), 640, natW);
                int h = Mathf.Clamp(PlayerPrefs.GetInt("BB_WinResH", 900), 480, natH);
                if (Screen.fullScreenMode != FullScreenMode.Windowed || Screen.width != w || Screen.height != h)
                {
                    Debug.Log($"[BBHost-Display] External override detected (mode={Screen.fullScreenMode}, {Screen.width}x{Screen.height}) -> re-applying Windowed ({w}x{h})");
                    ApplyDisplayModeFromPrefs();
                }
            }
            else
            {
                IntPtr hwnd = GetGameHwnd();
            if (hwnd != IntPtr.Zero) SetWindowText(hwnd, "Monolith");
                bool sizeMismatch = (Screen.width != natW || (Screen.height != natH && Screen.height != natH + 1));
                bool styleMismatch = false;
                if (hwnd != IntPtr.Zero)
                {
                    long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                    styleMismatch = (style & (WS_CAPTION | WS_THICKFRAME)) != 0;
                }
                if (sizeMismatch || styleMismatch)
                {
                    Debug.Log($"[BBHost-Display] Re-applying Borderless Win32 style ({Screen.width}x{Screen.height} -> {natW}x{natH + 1})");
                    ApplyBorderlessWin32Style(hwnd, natW, natH);
                }
            }
        }

        private void UpdateSkillAimMouse()
        {
            if (!Application.isFocused || _luaEnv == null || _doStr == null) return;
            bool isLocked = (Cursor.lockState == CursorLockMode.Locked) && _actionCamLocked;
            if (isLocked)
            {
                try
                {
                    var sRet = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_is_scripted_camera_active and _G._bb_is_scripted_camera_active() or false", "BBSkillAimScriptedChk", null }) as object[];
                    if (sRet != null && sRet.Length > 0 && sRet[0] is bool sc && sc)
                    {
                        isLocked = false;
                    }
                }
                catch { }
            }
            if (!isLocked && (!Cursor.visible || Cursor.lockState != CursorLockMode.None))
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                SyncCursorModeForDisplay();
            }
            // Leave native click-and-drag on the skill button untouched when cursor is unlocked and LMB is held
            if (!isLocked && Input.GetMouseButton(0)) return;
            Vector3 mp = Input.mousePosition;
            float mdx = isLocked ? Input.GetAxis("Mouse X") * _sensX : 0f;
            float mdy = isLocked ? Input.GetAxis("Mouse Y") * _sensY : 0f;
            try
            {
                string cmd = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "if _G._bb_update_skill_aim then _G._bb_update_skill_aim({0}, {1:F2}, {2:F2}, {3:F4}, {4:F4}) end",
                    isLocked ? "true" : "false", mp.x, mp.y, mdx, mdy);
                _doStr.Invoke(_luaEnv, new object[] { cmd, "BBSkillAim", null });
            }
            catch { }
        }

        private static void ApplyFirstInstallDefaults()
        {
            try
            {
                bool changed = false;
                if (!PlayerPrefs.HasKey("BB_3DView"))
                {
                    PlayerPrefs.SetInt("BB_3DView", 1);
                    changed = true;
                    Debug.Log("[BBHost-Defaults] First launch: set BB_3DView=1 (3D View)");
                }
                if (!PlayerPrefs.HasKey("SelectLanguageKey"))
                {
                    PlayerPrefs.SetInt("SelectLanguageKey", 3);
                    changed = true;
                    Debug.Log("[BBHost-Defaults] First launch: set SelectLanguageKey=3 (English)");
                }
                if (!PlayerPrefs.HasKey("SelectTextLanguageKey"))
                {
                    PlayerPrefs.SetInt("SelectTextLanguageKey", 3);
                    changed = true;
                    Debug.Log("[BBHost-Defaults] First launch: set SelectTextLanguageKey=3 (English)");
                }
                if (!PlayerPrefs.HasKey("SelectStoryVoiceLanguageKey"))
                {
                    PlayerPrefs.SetInt("SelectStoryVoiceLanguageKey", 3);
                    changed = true;
                    Debug.Log("[BBHost-Defaults] First launch: set SelectStoryVoiceLanguageKey=3 (English)");
                }
                if (!PlayerPrefs.HasKey("BUDDY_VOICE_LANGUAGE_LIST_KEY"))
                {
                    PlayerPrefs.SetString("BUDDY_VOICE_LANGUAGE_LIST_KEY", "EN");
                    changed = true;
                    Debug.Log("[BBHost-Defaults] First launch: set BUDDY_VOICE_LANGUAGE_LIST_KEY=EN");
                }
                if (changed)
                {
                    PlayerPrefs.Save();
                }
                else
                {
                    Debug.Log($"[BBHost-Defaults] Existing prefs preserved (BB_3DView={PlayerPrefs.GetInt("BB_3DView", -1)}, SelectLanguageKey={PlayerPrefs.GetInt("SelectLanguageKey", -1)}, SelectTextLanguageKey={PlayerPrefs.GetInt("SelectTextLanguageKey", -1)}, SelectStoryVoiceLanguageKey={PlayerPrefs.GetInt("SelectStoryVoiceLanguageKey", -1)}, BUDDY_VOICE_LANGUAGE_LIST_KEY={PlayerPrefs.GetString("BUDDY_VOICE_LANGUAGE_LIST_KEY", "")})");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[BBHost-Defaults] Failed applying first-install defaults: " + ex.Message);
            }
        }

        private void CaptureOriginalQualitySettings()
        {
            if (_gfxOrigQualityCaptured) return;
            _gfxOrigQualityCaptured = true;
            _origAniso = QualitySettings.anisotropicFiltering;
            _origMasterTexLimit = QualitySettings.masterTextureLimit;
            _origLodBias = QualitySettings.lodBias;
            _origPixelLights = QualitySettings.pixelLightCount;
            _origShadowRes = QualitySettings.shadowResolution;
            _origShadowCascades = QualitySettings.shadowCascades;
            _origShadowProj = QualitySettings.shadowProjection;
            if (_debugEnabled)
            {
                Debug.Log($"[BBHost-Gfx] Captured original QualitySettings: aniso={_origAniso}, masterTexLimit={_origMasterTexLimit}, lodBias={_origLodBias:F2}, pixelLights={_origPixelLights}, shadowRes={_origShadowRes}, cascades={_origShadowCascades}, shadowProj={_origShadowProj}");
            }
        }

        private void LoadPcGraphicsPrefs()
        {
            _gfxNativeRes = Mathf.Clamp(PlayerPrefs.GetInt("BBGfx_NativeRes", 0), 0, 1);
            _gfxShadowRes = Mathf.Clamp(PlayerPrefs.GetInt("BBGfx_ShadowRes", 0), 0, 2);
            _gfxQualityBoost = Mathf.Clamp(PlayerPrefs.GetInt("BBGfx_QualityBoost", 0), 0, 2);
            _gfxWaterReflLevel = Mathf.Clamp(PlayerPrefs.GetInt("BBGfx_WaterRefl", 0), 0, 3);
        }

        private void ApplyPcGraphicsQualityOverrides()
        {
            CaptureOriginalQualitySettings();

            // Scene Quality Boost
            if (_gfxQualityBoost == 0)
            {
                QualitySettings.anisotropicFiltering = _origAniso;
                QualitySettings.masterTextureLimit = _origMasterTexLimit;
                QualitySettings.lodBias = _origLodBias;
                QualitySettings.pixelLightCount = _origPixelLights;
            }
            else if (_gfxQualityBoost == 1)
            {
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
                QualitySettings.masterTextureLimit = 0;
                QualitySettings.lodBias = 1.50f;
                QualitySettings.pixelLightCount = 4;
            }
            else
            {
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
                QualitySettings.masterTextureLimit = 0;
                QualitySettings.lodBias = 2.00f;
                QualitySettings.pixelLightCount = 8;
            }

            // Shadow Resolution
            if (_gfxShadowRes == 0)
            {
                BBAdvGfxShadowLock.TargetSize = 0;
                QualitySettings.shadowResolution = _origShadowRes;
                QualitySettings.shadowCascades = _origShadowCascades;
                QualitySettings.shadowProjection = _origShadowProj;
            }
            else if (_gfxShadowRes == 1)
            {
                BBAdvGfxShadowLock.TargetSize = 1024;
                QualitySettings.shadowResolution = ShadowResolution.High;
                QualitySettings.shadowCascades = 2;
                QualitySettings.shadowProjection = ShadowProjection.StableFit;
            }
            else
            {
                BBAdvGfxShadowLock.TargetSize = 2048;
                QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
                QualitySettings.shadowCascades = 4;
                QualitySettings.shadowProjection = ShadowProjection.CloseFit;
            }
        }

        public void ApplyPcGraphicsSettings()
        {
            LoadPcGraphicsPrefs();
            ApplyPcGraphicsQualityOverrides();
            _lastAdvGfxDiagKey = "";
            _advGfxPollTimer = 0f;
            _advGfxLastActiveGroupCount = -1;

            // Reconfigure existing water groups live without restarting
            if (_gfxWaterReflLevel == 0)
            {
                PruneWaterReflGroups();
                foreach (var g in _advGfxWaterReflGroups)
                {
                    if (g.LeaderComponent != null && g.LeaderComponent.enabled)
                        g.LeaderComponent.enabled = false;
                    ApplySharedTexToFollowers(g, null, 0.25f, true);
                    RestoreLeaderStrength(g);
                }
            }
            else
            {
                GetWaterReflTierParams(_gfxWaterReflLevel, out int texSize, out float strength, out _, out _);
                Type sprType = GetScenePlanarReflectionType();
                PruneWaterReflGroups();
                foreach (var g in _advGfxWaterReflGroups)
                {
                    if (sprType != null && g.LeaderComponent != null)
                    {
                        SetSprField(sprType, g.LeaderComponent, "PerformanceMode", true);
                        SetSprField(sprType, g.LeaderComponent, "KAWASE_BLUR", true);
                        SetSprField(sprType, g.LeaderComponent, "mTextureSize", texSize);
                        SetSprField(sprType, g.LeaderComponent, "ClipPlaneOffset", 0.015f);
                        SetSprField(sprType, g.LeaderComponent, "ReflectionStrength", strength);
                    }
                }
            }

            Debug.Log($"[BBHost-Gfx] Applied settings: NativeRes={_gfxNativeRes}, ShadowRes={_gfxShadowRes}, QualityBoost={_gfxQualityBoost}, WaterRefl={_gfxWaterReflLevel}");
            PollAdvancedGraphicsDiagnostics(true);
            UpdateVisibleWaterPlanarReflections();
        }

        private static void GetWaterReflTierParams(int level, out int texSize, out float strength, out int maxGroups, out float minArea)
        {
            switch (level)
            {
                case 1: // Low
                    texSize = 256; strength = 0.22f; maxGroups = 1; minArea = 0f; break;
                case 2: // Medium
                    texSize = 512; strength = 0.25f; maxGroups = 2; minArea = 1000f; break;
                case 3: // High
                    texSize = 1024; strength = 0.30f; maxGroups = int.MaxValue; minArea = 0f; break;
                default:
                    texSize = 0; strength = 0f; maxGroups = 0; minArea = 0f; break;
            }
        }

        private void OnAdvGfxSceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            ApplyPcGraphicsQualityOverrides();
            _lastAdvGfxDiagKey = "";
            _advGfxPollTimer = 0.25f;
            _advGfxWaterReflVerifyTimer = -1f;
            _advGfxLastActiveGroupCount = -1;
            PruneWaterReflGroups();
        }

        private void PollAdvancedGraphicsDiagnostics(bool forceImmediate = false)
        {
            if (!forceImmediate)
            {
                _advGfxPollTimer -= Time.unscaledDeltaTime;
                if (_advGfxPollTimer > 0f) return;
                _advGfxPollTimer = 1.0f;
            }

            bool anyEnhanced = (_gfxNativeRes > 0 || _gfxShadowRes > 0 || _gfxQualityBoost > 0 || _gfxWaterReflLevel > 0);
            if (!forceImmediate && !anyEnhanced && !_debugEnabled) return;

            try
            {
                string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "";
                Camera cam = Camera.main;
                if (cam == null)
                {
                    var allCams = Camera.allCameras;
                    for (int i = 0; i < allCams.Length; i++)
                    {
                        if (allCams[i] != null && allCams[i].name == "GameCamera")
                        {
                            cam = allCams[i];
                            break;
                        }
                    }
                    if (cam == null && allCams.Length > 0) cam = allCams[0];
                }
                int camId = cam != null ? cam.GetInstanceID() : 0;
                int rtId = (cam != null && cam.targetTexture != null) ? cam.targetTexture.GetInstanceID() : 0;
                string key = $"{sceneName}|{camId}|{rtId}|{_gfxNativeRes}|{_gfxShadowRes}|{_gfxQualityBoost}|{_gfxWaterReflLevel}";
                if (!forceImmediate && key == _lastAdvGfxDiagKey) return;
                _lastAdvGfxDiagKey = key;

                ApplyPcGraphicsQualityOverrides();

                RenderTexture sceneRt = null;
                if (cam != null && cam.targetTexture != null && cam.targetTexture.name == "SceneCameraRT")
                {
                    sceneRt = cam.targetTexture;
                }
                else
                {
                    var rts = Resources.FindObjectsOfTypeAll<RenderTexture>();
                    for (int i = 0; i < rts.Length; i++)
                    {
                        if (rts[i] != null && rts[i].name == "SceneCameraRT")
                        {
                            sceneRt = rts[i];
                            break;
                        }
                    }
                }

                Camera shadowCam = null;
                var allCamsDiag = Camera.allCameras;
                for (int i = 0; i < allCamsDiag.Length; i++)
                {
                    if (allCamsDiag[i] != null && allCamsDiag[i].name == "ShadowCamera")
                    {
                        shadowCam = allCamsDiag[i];
                        break;
                    }
                }
                if (shadowCam == null)
                {
                    var allCamsRes = Resources.FindObjectsOfTypeAll<Camera>();
                    for (int i = 0; i < allCamsRes.Length; i++)
                    {
                        if (allCamsRes[i] != null && allCamsRes[i].name == "ShadowCamera")
                        {
                            shadowCam = allCamsRes[i];
                            break;
                        }
                    }
                }

                // Native Scene Resolution (On = Screen res, Off = restore captured original)
                if (sceneRt != null)
                {
                    int rtKey = sceneRt.GetInstanceID();
                    if (!_origSceneRTStates.TryGetValue(rtKey, out var origRt))
                    {
                        origRt = new RtOrigState
                        {
                            Width = sceneRt.width,
                            Height = sceneRt.height,
                            Format = sceneRt.format,
                            Depth = sceneRt.depth,
                            AA = sceneRt.antiAliasing,
                            Filter = sceneRt.filterMode,
                            Wrap = sceneRt.wrapMode
                        };
                        _origSceneRTStates[rtKey] = origRt;
                    }

                    int targetW = _gfxNativeRes > 0 ? Screen.width : origRt.Width;
                    int targetH = _gfxNativeRes > 0
                        ? ((Screen.height > 1 && (Screen.height % 2) == 1) ? Screen.height - 1 : Screen.height)
                        : origRt.Height;
                    RenderTextureFormat targetFmt = _gfxNativeRes > 0 ? RenderTextureFormat.ARGBHalf : origRt.Format;
                    int targetDepth = _gfxNativeRes > 0 ? 24 : origRt.Depth;
                    int targetAA = _gfxNativeRes > 0 ? 4 : origRt.AA;

                    bool needResize = (sceneRt.width != targetW || sceneRt.height != targetH);
                    if (needResize)
                    {
                        int oldW = sceneRt.width;
                        int oldH = sceneRt.height;
                        var boundCams = new List<Camera>();
                        foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
                        {
                            if (c != null && c.targetTexture == sceneRt) boundCams.Add(c);
                        }
                        try
                        {
                            sceneRt.Release();
                            sceneRt.width = targetW;
                            sceneRt.height = targetH;
                            sceneRt.format = targetFmt;
                            sceneRt.depth = targetDepth;
                            sceneRt.antiAliasing = targetAA;
                            sceneRt.Create();
                            for (int i = 0; i < boundCams.Count; i++)
                            {
                                if (boundCams[i] != null) boundCams[i].targetTexture = sceneRt;
                            }
                            Debug.Log($"[BBHost-Gfx] SceneCameraRT: {oldW}x{oldH} -> {sceneRt.width}x{sceneRt.height} (fmt={sceneRt.format}, depth={sceneRt.depth}, aa={sceneRt.antiAliasing})");
                        }
                        catch (Exception rtex)
                        {
                            Debug.LogWarning($"[BBHost-Gfx] SceneCameraRT resize failed: {rtex.Message}");
                        }
                    }
                }

                // Shadow Resolution (Off = restore captured original, Medium = 1024, High = 2048)
                if (shadowCam != null && _gfxShadowRes > 0)
                {
                    if (shadowCam.GetComponent<BBAdvGfxShadowLock>() == null)
                    {
                        shadowCam.gameObject.AddComponent<BBAdvGfxShadowLock>();
                    }
                }
                if (shadowCam != null && shadowCam.targetTexture != null && shadowCam.targetTexture.name == "shadow")
                {
                    var shRt = shadowCam.targetTexture;
                    int shKey = shRt.GetInstanceID();
                    if (!_origShadowRTStates.TryGetValue(shKey, out var origSh))
                    {
                        origSh = new RtOrigState
                        {
                            Width = shRt.width,
                            Height = shRt.height,
                            Format = shRt.format,
                            Depth = shRt.depth,
                            AA = shRt.antiAliasing,
                            Filter = shRt.filterMode,
                            Wrap = shRt.wrapMode
                        };
                        _origShadowRTStates[shKey] = origSh;
                    }

                    int desiredShadow = _gfxShadowRes == 1 ? 1024 : (_gfxShadowRes == 2 ? 2048 : origSh.Width);
                    int desiredShadowH = _gfxShadowRes > 0 ? desiredShadow : origSh.Height;
                    if (shRt.width != desiredShadow || shRt.height != desiredShadowH)
                    {
                        int sOldW = shRt.width;
                        int sOldH = shRt.height;
                        try
                        {
                            shRt.Release();
                            shRt.width = desiredShadow;
                            shRt.height = desiredShadowH;
                            shRt.format = origSh.Format;
                            shRt.depth = origSh.Depth;
                            shRt.filterMode = origSh.Filter;
                            shRt.wrapMode = origSh.Wrap;
                            shRt.antiAliasing = origSh.AA;
                            shRt.Create();
                            shadowCam.targetTexture = shRt;
                            Debug.Log($"[BBHost-Gfx] ShadowCamera RT 'shadow': {sOldW}x{sOldH} -> {shRt.width}x{shRt.height}");
                        }
                        catch (Exception shex)
                        {
                            Debug.LogWarning($"[BBHost-Gfx] ShadowCamera RT resize failed: {shex.Message}");
                        }
                    }
                }

                if (_debugEnabled)
                {
                    string camInfo = cam != null
                        ? $"{cam.name}(allowHDR={cam.allowHDR}, rt={(cam.targetTexture != null ? $"{cam.targetTexture.name}:{cam.targetTexture.width}x{cam.targetTexture.height}/{cam.targetTexture.format}" : "none")})"
                        : "none";
                    string sceneRtInfo = sceneRt != null
                        ? $"present({sceneRt.width}x{sceneRt.height}, vs Screen={Screen.width}x{Screen.height}, fmt={sceneRt.format}, depth={sceneRt.depth}, aa={sceneRt.antiAliasing})"
                        : $"absent(Screen={Screen.width}x{Screen.height})";
                    string shadowCamInfo = shadowCam != null
                        ? (shadowCam.targetTexture != null
                            ? $"present(rt={shadowCam.targetTexture.name}:{shadowCam.targetTexture.width}x{shadowCam.targetTexture.height})"
                            : "present(rt=none)")
                        : "absent";
                    Debug.Log($"[BBHost-Gfx] scene={sceneName} cam={camInfo} SceneCameraRT={sceneRtInfo} ShadowCamera={shadowCamInfo}");
                    Debug.Log($"[BBHost-Gfx] QualitySettings: aniso={QualitySettings.anisotropicFiltering}, masterTexLimit={QualitySettings.masterTextureLimit}, lodBias={QualitySettings.lodBias:F2}, pixelLights={QualitySettings.pixelLightCount}, shadowRes={QualitySettings.shadowResolution}, cascades={QualitySettings.shadowCascades}, shadowProj={QualitySettings.shadowProjection}");
                    LogReflectionDiagnosticsOnce();
                }

                if (_gfxWaterReflLevel > 0 && cam != null && cam.name == "GameCamera")
                {
                    EnsureWaterPlanarReflections(sceneName, cam);
                }
            }
            catch (Exception ex)
            {
                if (_debugEnabled) Debug.LogWarning("[BBHost-Gfx] Diag error: " + ex.Message);
            }
        }

        private Type GetScenePlanarReflectionType()
        {
            if (_advGfxSprTypeLookedUp) return _advGfxSprType;
            _advGfxSprTypeLookedUp = true;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var t = asm.GetType("ScenePlanarReflection", false);
                        if (t != null) { _advGfxSprType = t; break; }
                        foreach (var at in asm.GetTypes())
                        {
                            if (at != null && at.Name == "ScenePlanarReflection")
                            {
                                _advGfxSprType = at;
                                break;
                            }
                        }
                        if (_advGfxSprType != null) break;
                    }
                    catch { }
                }
            }
            catch { }
            return _advGfxSprType;
        }

        private static bool SetSprField(Type t, object target, string fieldName, object value)
        {
            var fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fi == null) return false;
            try
            {
                if (fi.FieldType == typeof(LayerMask) && value is int iv)
                {
                    fi.SetValue(target, new LayerMask { value = iv });
                }
                else
                {
                    fi.SetValue(target, value);
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BBHost-AdvGfx] ScenePlanarReflection.{fieldName} set failed: {ex.Message}");
                return false;
            }
        }

        private void EnsureSprReflectionFields()
        {
            if (_advGfxSprFieldsLookedUp) return;
            Type sprType = GetScenePlanarReflectionType();
            if (sprType == null) return;
            _advGfxSprFieldsLookedUp = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _advGfxSprRtFi = sprType.GetField("RTReflectionTex", flags);
            _advGfxSprRtBlurFi = sprType.GetField("RTReflectionTexBlur", flags);
        }

        private void PruneWaterReflGroups()
        {
            for (int i = _advGfxWaterReflGroups.Count - 1; i >= 0; i--)
            {
                var g = _advGfxWaterReflGroups[i];
                if (g == null || g.Leader == null || g.LeaderComponent == null)
                {
                    _advGfxWaterReflGroups.RemoveAt(i);
                    continue;
                }
                g.Members.RemoveAll(m => m == null);
                if (g.Members.Count == 0)
                {
                    _advGfxWaterReflGroups.RemoveAt(i);
                }
            }
        }

        private int ComputeTightenedReflectLayers(string sceneName, Camera gameCam)
        {
            const int BASE_MASK = unchecked((int)0xFFE5FF37);
            if (_advGfxSceneReflectMasks.TryGetValue(sceneName, out int cached))
            {
                return cached;
            }

            bool logLayers = _debugEnabled && _advGfxLoggedLayerMaskScenes.Add(sceneName);
            if (logLayers)
            {
                var baseNames = new List<string>();
                for (int bit = 0; bit < 32; bit++)
                {
                    if ((BASE_MASK & (1 << bit)) == 0) continue;
                    string ln = LayerMask.LayerToName(bit);
                    baseNames.Add(string.IsNullOrEmpty(ln) ? $"{bit}:<unnamed>" : $"{bit}:{ln}");
                }
                Debug.Log($"[BBHost-AdvGfx] BaseReflectLayers(scene={sceneName}, mask=0x{BASE_MASK:X8}): [{string.Join(", ", baseNames)}]");
            }

            int mask = (gameCam != null ? gameCam.cullingMask : ~0) & BASE_MASK;
            var excluded = new List<string>();
            string[] excludeTokens = new string[]
            {
                "ui", "effect", "fx", "particle", "grass", "foliage",
                "decal", "trigger", "shadow", "outline", "post", "water", "fog"
            };
            string[] keepTokens = new string[]
            {
                "default", "character", "scene", "wall", "ground"
            };

            for (int bit = 0; bit < 32; bit++)
            {
                int bitMask = (1 << bit);
                if ((mask & bitMask) == 0) continue;
                string ln = LayerMask.LayerToName(bit);
                if (string.IsNullOrEmpty(ln)) continue;
                string low = ln.ToLowerInvariant();

                bool forceKeep = false;
                for (int k = 0; k < keepTokens.Length; k++)
                {
                    if (low.Contains(keepTokens[k])) { forceKeep = true; break; }
                }
                if (forceKeep) continue;

                for (int e = 0; e < excludeTokens.Length; e++)
                {
                    if (low.Contains(excludeTokens[e]))
                    {
                        mask &= ~bitMask;
                        excluded.Add($"{bit}:{ln}");
                        break;
                    }
                }
            }

            if (mask == 0) mask = BASE_MASK;
            _advGfxSceneReflectMasks[sceneName] = mask;
            if (logLayers)
            {
                Debug.Log($"[BBHost-AdvGfx] TightenedReflectLayers(scene={sceneName}, mask=0x{mask:X8}, excluded=[{string.Join(", ", excluded)}])");
            }
            return mask;
        }

        private sealed class WaterCandidate
        {
            public Renderer Renderer;
            public string SceneName;
            public float PlaneY;
            public float Area;
            public string MatName;
        }

        private void EnsureWaterPlanarReflections(string sceneName, Camera gameCam)
        {
            Type sprType = GetScenePlanarReflectionType();
            if (sprType == null)
            {
                Debug.LogWarning("[BBHost-AdvGfx] WaterRefl: ScenePlanarReflection type not found");
                return;
            }

            if (_gfxWaterReflLevel <= 0) return;

            EnsureSprReflectionFields();
            PruneWaterReflGroups();

            GetWaterReflTierParams(_gfxWaterReflLevel, out int tierTexSize, out float tierStrength, out _, out _);
            bool logOtherShaders = _debugEnabled && !_advGfxLoggedOtherWaterScenes.Contains(sceneName);
            HashSet<string> otherWaterShaders = logOtherShaders ? new HashSet<string>(StringComparer.Ordinal) : null;
            int reflectMask = ComputeTightenedReflectLayers(sceneName, gameCam);
            const float PLANE_Y_TOL = 0.25f;

            var pending = new List<WaterCandidate>();
            foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (r == null || r.gameObject == null || !r.gameObject.scene.IsValid()) continue;
                if (!r.gameObject.activeInHierarchy || !r.enabled) continue;

                Material[] mats;
                try { mats = r.sharedMaterials; }
                catch { continue; }
                if (mats == null) continue;

                string waterMatName = null;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null || m.shader == null) continue;
                    string shName = m.shader.name;
                    if (shName == "Game/WaterAdvance")
                    {
                        if (waterMatName == null) waterMatName = m.name;
                    }
                    else if (logOtherShaders && !string.IsNullOrEmpty(shName))
                    {
                        if (shName.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0
                            || shName.IndexOf("Mirror", StringComparison.OrdinalIgnoreCase) >= 0
                            || shName.IndexOf("Reflect", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            otherWaterShaders.Add(shName);
                        }
                    }
                }
                if (waterMatName == null) continue;

                int rid = r.GetInstanceID();
                if (_advGfxWaterReflMemberIds.Contains(rid)) continue;

                Bounds b = r.bounds;
                float area = Mathf.Max(0f, b.size.x * b.size.z);
                if (area <= 0.001f) area = Mathf.Max(0f, b.size.x * b.size.y * b.size.z);

                pending.Add(new WaterCandidate
                {
                    Renderer = r,
                    SceneName = r.gameObject.scene.name,
                    PlaneY = b.center.y,
                    Area = area,
                    MatName = waterMatName
                });
            }

            if (logOtherShaders)
            {
                _advGfxLoggedOtherWaterScenes.Add(sceneName);
                if (otherWaterShaders.Count > 0)
                {
                    Debug.Log($"[BBHost-AdvGfx] OtherWaterShaders(scene={sceneName}, count={otherWaterShaders.Count}): [{string.Join(", ", otherWaterShaders)}]");
                }
                else
                {
                    Debug.Log($"[BBHost-AdvGfx] OtherWaterShaders(scene={sceneName}, count=0): []");
                }
            }

            if (pending.Count == 0) return;

            bool changed = false;
            var remaining = new List<WaterCandidate>();

            // Attach late-loaded renderers into matching existing Y groups as followers (disable any stray SPR)
            foreach (var c in pending)
            {
                WaterReflGroup matched = null;
                foreach (var g in _advGfxWaterReflGroups)
                {
                    if (g.SceneName == c.SceneName && Mathf.Abs(c.PlaneY - g.PlaneY) <= PLANE_Y_TOL)
                    {
                        matched = g;
                        break;
                    }
                }
                if (matched != null)
                {
                    var stray = c.Renderer.gameObject.GetComponent(sprType) as MonoBehaviour;
                    if (stray != null && stray != matched.LeaderComponent && stray.enabled)
                    {
                        stray.enabled = false;
                    }
                    matched.Members.Add(c.Renderer);
                    _advGfxWaterReflMemberIds.Add(c.Renderer.GetInstanceID());
                    changed = true;
                    Debug.Log($"[BBHost-AdvGfx] WaterRefl follower '{c.Renderer.gameObject.name}' joined group Y={matched.PlaneY:F2} (leader='{matched.Leader.name}')");
                }
                else
                {
                    remaining.Add(c);
                }
            }

            // Cluster remaining candidates by (SceneName, PlaneY tolerance 0.25f)
            var clusters = new List<List<WaterCandidate>>();
            foreach (var c in remaining)
            {
                List<WaterCandidate> targetCluster = null;
                foreach (var cl in clusters)
                {
                    if (cl[0].SceneName == c.SceneName && Mathf.Abs(c.PlaneY - cl[0].PlaneY) <= PLANE_Y_TOL)
                    {
                        targetCluster = cl;
                        break;
                    }
                }
                if (targetCluster == null)
                {
                    targetCluster = new List<WaterCandidate>();
                    clusters.Add(targetCluster);
                }
                targetCluster.Add(c);
            }

            foreach (var cl in clusters)
            {
                // Pick the single largest horizontal bounds area renderer as the leader
                WaterCandidate leaderCand = cl[0];
                float avgY = 0f;
                for (int i = 0; i < cl.Count; i++)
                {
                    avgY += cl[i].PlaneY;
                    if (cl[i].Area > leaderCand.Area) leaderCand = cl[i];
                }
                avgY /= cl.Count;

                int groupMask = ComputeTightenedReflectLayers(leaderCand.SceneName, gameCam);
                MonoBehaviour leaderComp = leaderCand.Renderer.gameObject.GetComponent(sprType) as MonoBehaviour;
                if (leaderComp == null)
                {
                    try { leaderComp = leaderCand.Renderer.gameObject.AddComponent(sprType) as MonoBehaviour; }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[BBHost-AdvGfx] WaterRefl attach failed on leader '{leaderCand.Renderer.gameObject.name}': {ex.Message}");
                        continue;
                    }
                }
                if (leaderComp == null) continue;

                SetSprField(sprType, leaderComp, "PerformanceMode", true);
                SetSprField(sprType, leaderComp, "KAWASE_BLUR", true);
                SetSprField(sprType, leaderComp, "mTextureSize", tierTexSize);
                SetSprField(sprType, leaderComp, "ClipPlaneOffset", 0.015f);
                SetSprField(sprType, leaderComp, "ReflectionStrength", tierStrength);
                SetSprField(sprType, leaderComp, "ReflectLayers", groupMask);
                leaderComp.enabled = false;

                float origStr = -1f;
                try
                {
                    var lm = leaderCand.Renderer.sharedMaterials;
                    if (lm != null)
                    {
                        for (int i = 0; i < lm.Length; i++)
                        {
                            var m = lm[i];
                            if (m != null && m.shader != null && m.shader.name == "Game/WaterAdvance" && m.HasProperty("_ReflectionStrength"))
                            {
                                origStr = m.GetFloat("_ReflectionStrength");
                                break;
                            }
                        }
                    }
                }
                catch { }

                var grp = new WaterReflGroup
                {
                    SceneName = leaderCand.SceneName,
                    PlaneY = avgY,
                    LeaderArea = leaderCand.Area,
                    Leader = leaderCand.Renderer,
                    LeaderComponent = leaderComp,
                    OrigStrength = origStr,
                    Configured = true
                };

                var memberNames = new List<string>();
                for (int i = 0; i < cl.Count; i++)
                {
                    var cand = cl[i];
                    if (cand != leaderCand)
                    {
                        var stray = cand.Renderer.gameObject.GetComponent(sprType) as MonoBehaviour;
                        if (stray != null && stray.enabled)
                        {
                            stray.enabled = false;
                        }
                    }
                    grp.Members.Add(cand.Renderer);
                    _advGfxWaterReflMemberIds.Add(cand.Renderer.GetInstanceID());
                    memberNames.Add(cand.Renderer.gameObject.name);
                }

                _advGfxWaterReflGroups.Add(grp);
                changed = true;
                if (_debugEnabled)
                {
                    Debug.Log($"[BBHost-AdvGfx] WaterRefl group(scene={grp.SceneName}, Y={grp.PlaneY:F2}, leader='{grp.Leader.gameObject.name}', area={leaderCand.Area:F1}, members=[{string.Join(", ", memberNames)}], size={tierTexSize}, blur=True, perf=True, strength={tierStrength:F2}, mask=0x{groupMask:X8})");
                }
            }

            if (changed)
            {
                _advGfxLastActiveGroupCount = -1;
                _advGfxWaterReflVerifyTimer = 1.0f;
                UpdateVisibleWaterPlanarReflections();
            }
        }

        private Texture GetLeaderReflectionTexture(WaterReflGroup grp)
        {
            if (grp.Leader != null)
            {
                Material[] mats = null;
                try { mats = grp.Leader.sharedMaterials; } catch { }
                if (mats != null)
                {
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var m = mats[i];
                        if (m == null || m.shader == null || m.shader.name != "Game/WaterAdvance") continue;
                        if (m.HasProperty("_ReflectTex"))
                        {
                            var tx = m.GetTexture("_ReflectTex");
                            if (tx != null) return tx;
                        }
                    }
                }
            }
            if (grp.LeaderComponent != null)
            {
                EnsureSprReflectionFields();
                if (_advGfxSprRtFi != null)
                {
                    try
                    {
                        var rt = _advGfxSprRtFi.GetValue(grp.LeaderComponent) as Texture;
                        if (rt != null) return rt;
                    }
                    catch { }
                }
                if (_advGfxSprRtBlurFi != null)
                {
                    try
                    {
                        var rt = _advGfxSprRtBlurFi.GetValue(grp.LeaderComponent) as Texture;
                        if (rt != null) return rt;
                    }
                    catch { }
                }
            }
            return null;
        }

        private static void RestoreLeaderStrength(WaterReflGroup grp)
        {
            if (grp == null || grp.Leader == null || grp.OrigStrength < 0f) return;
            try
            {
                var mats = grp.Leader.sharedMaterials;
                if (mats == null) return;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m != null && m.shader != null && m.shader.name == "Game/WaterAdvance" && m.HasProperty("_ReflectionStrength"))
                    {
                        m.SetFloat("_ReflectionStrength", grp.OrigStrength);
                    }
                }
            }
            catch { }
        }

        private static void ApplySharedTexToFollowers(WaterReflGroup grp, Texture sharedTex, float strength, bool clearIfNull = false)
        {
            for (int i = 0; i < grp.Members.Count; i++)
            {
                var r = grp.Members[i];
                if (r == null || r == grp.Leader) continue;
                Material[] mats = null;
                try { mats = r.sharedMaterials; } catch { }
                if (mats == null) continue;
                for (int j = 0; j < mats.Length; j++)
                {
                    var m = mats[j];
                    if (m == null || m.shader == null || m.shader.name != "Game/WaterAdvance") continue;
                    if (m.HasProperty("_ReflectTex"))
                    {
                        var cur = m.GetTexture("_ReflectTex");
                        if (sharedTex != null)
                        {
                            if (cur != sharedTex) m.SetTexture("_ReflectTex", sharedTex);
                        }
                        else if (clearIfNull && grp.LastSharedTex != null && cur == grp.LastSharedTex)
                        {
                            m.SetTexture("_ReflectTex", null);
                        }
                    }
                    if (sharedTex != null && m.HasProperty("_ReflectionStrength"))
                    {
                        if (Mathf.Abs(m.GetFloat("_ReflectionStrength") - strength) > 0.001f)
                        {
                            m.SetFloat("_ReflectionStrength", strength);
                        }
                    }
                    else if (sharedTex == null && clearIfNull && grp.OrigStrength >= 0f && m.HasProperty("_ReflectionStrength"))
                    {
                        if (Mathf.Abs(m.GetFloat("_ReflectionStrength") - grp.OrigStrength) > 0.001f)
                        {
                            m.SetFloat("_ReflectionStrength", grp.OrigStrength);
                        }
                    }
                }
            }
            grp.LastSharedTex = sharedTex;
        }

        private void UpdateVisibleWaterPlanarReflections()
        {
            PruneWaterReflGroups();
            if (_advGfxWaterReflGroups.Count == 0)
            {
                _advGfxLastActiveGroupCount = 0;
                return;
            }

            Camera gameCam = null;
            var mainCam = Camera.main;
            if (mainCam != null && mainCam.name == "GameCamera")
            {
                gameCam = mainCam;
            }
            else
            {
                foreach (var c in Camera.allCameras)
                {
                    if (c != null && c.name == "GameCamera") { gameCam = c; break; }
                }
            }

            if (_gfxWaterReflLevel <= 0 || gameCam == null)
            {
                foreach (var g in _advGfxWaterReflGroups)
                {
                    if (g.LeaderComponent != null && g.LeaderComponent.enabled)
                    {
                        g.LeaderComponent.enabled = false;
                    }
                    ApplySharedTexToFollowers(g, null, 0f, true);
                }
                if (_advGfxLastActiveGroupCount != 0)
                {
                    _advGfxLastActiveGroupCount = 0;
                    if (_debugEnabled && _gfxWaterReflLevel > 0)
                    {
                        Debug.Log($"[BBHost-AdvGfx] WaterRefl activeGroups=0/{_advGfxWaterReflGroups.Count} (no GameCamera)");
                    }
                }
                return;
            }

            GetWaterReflTierParams(_gfxWaterReflLevel, out _, out float tierStrength, out int maxGroups, out float minArea);
            string activeSceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            GeometryUtility.CalculateFrustumPlanes(gameCam, _advGfxFrustumPlanes);

            // Collect visible eligible groups (respecting tier minArea), sorted largest-first when maxGroups is capped
            var visibleGroups = new List<WaterReflGroup>();
            for (int gi = 0; gi < _advGfxWaterReflGroups.Count; gi++)
            {
                var g = _advGfxWaterReflGroups[gi];
                if (g.SceneName != activeSceneName || g.LeaderArea < minArea) continue;
                bool anyVisible = false;
                for (int i = 0; i < g.Members.Count; i++)
                {
                    var r = g.Members[i];
                    if (r != null && r.gameObject != null && r.gameObject.activeInHierarchy && r.enabled
                        && GeometryUtility.TestPlanesAABB(_advGfxFrustumPlanes, r.bounds))
                    {
                        anyVisible = true;
                        break;
                    }
                }
                if (anyVisible) visibleGroups.Add(g);
            }

            if (visibleGroups.Count > maxGroups)
            {
                visibleGroups.Sort((a, b) => b.LeaderArea.CompareTo(a.LeaderArea));
                visibleGroups.RemoveRange(maxGroups, visibleGroups.Count - maxGroups);
            }

            int activeCount = 0;
            var activeLeaders = _debugEnabled ? new List<string>() : null;
            for (int gi = 0; gi < _advGfxWaterReflGroups.Count; gi++)
            {
                var g = _advGfxWaterReflGroups[gi];
                bool shouldEnable = visibleGroups.Contains(g);
                if (g.LeaderComponent != null && g.LeaderComponent.enabled != shouldEnable)
                {
                    g.LeaderComponent.enabled = shouldEnable;
                }
                if (shouldEnable)
                {
                    activeCount++;
                    if (activeLeaders != null)
                        activeLeaders.Add($"{g.Leader.gameObject.name}(Y={g.PlaneY:F2}, n={g.Members.Count})");
                    Texture sharedTex = GetLeaderReflectionTexture(g);
                    if (sharedTex != null)
                    {
                        ApplySharedTexToFollowers(g, sharedTex, tierStrength, false);
                    }
                }
            }

            if (activeCount != _advGfxLastActiveGroupCount)
            {
                _advGfxLastActiveGroupCount = activeCount;
                if (_debugEnabled)
                {
                    Debug.Log($"[BBHost-AdvGfx] WaterRefl activeGroups={activeCount}/{_advGfxWaterReflGroups.Count}: [{string.Join(", ", activeLeaders)}]");
                }
            }
        }

        private void VerifyWaterPlanarReflections()
        {
            EnsureSprReflectionFields();
            PruneWaterReflGroups();
            foreach (var g in _advGfxWaterReflGroups)
            {
                var comp = g.LeaderComponent;
                if (comp == null || comp.gameObject == null) continue;
                string rtStr = "missing-field";
                if (_advGfxSprRtFi != null)
                {
                    try
                    {
                        var rt = _advGfxSprRtFi.GetValue(comp) as RenderTexture;
                        rtStr = rt != null ? $"{rt.name}({rt.width}x{rt.height}/{rt.format})" : "null";
                    }
                    catch { rtStr = "<err>"; }
                }

                string matInfo = "no-renderer";
                var r = g.Leader;
                if (r != null)
                {
                    var mats = r.sharedMaterials;
                    var parts = new List<string>();
                    if (mats != null)
                    {
                        for (int i = 0; i < mats.Length; i++)
                        {
                            var m = mats[i];
                            if (m == null || m.shader == null || m.shader.name != "Game/WaterAdvance") continue;
                            string r1 = m.HasProperty("_ReflectTex") ? FormatGlobalTexInfo(m.GetTexture("_ReflectTex")) : "n/a";
                            string r2 = m.HasProperty("_ReflectionTex") ? FormatGlobalTexInfo(m.GetTexture("_ReflectionTex")) : "n/a";
                            parts.Add($"'{m.name}'(_ReflectTex={r1}, _ReflectionTex={r2})");
                        }
                    }
                    matInfo = parts.Count > 0 ? string.Join(", ", parts) : "no-water-mat";
                }
                Debug.Log($"[BBHost-AdvGfx] WaterRefl verify leader='{comp.name}' (Y={g.PlaneY:F2}, members={g.Members.Count}, enabled={comp.enabled}): RTReflectionTex={rtStr} | {matInfo}");
            }
        }

        private static string FormatGlobalTexInfo(Texture dt)
        {
            if (dt == null) return "null";
            if (dt is RenderTexture drt)
                return $"{drt.name}({drt.width}x{drt.height}/{drt.format})";
            return $"{dt.name}({dt.width}x{dt.height}/{dt.GetType().Name})";
        }

        private void LogReflectionDiagnosticsOnce()
        {
            string customRefl = RenderSettings.customReflection != null
                ? $"{RenderSettings.customReflection.name}({RenderSettings.customReflection.width}x{RenderSettings.customReflection.height}/{RenderSettings.customReflection.GetType().Name})"
                : "null";
            Debug.Log($"[BBHost-AdvGfx] RenderSettings: mode={RenderSettings.defaultReflectionMode}, res={RenderSettings.defaultReflectionResolution}, intensity={RenderSettings.reflectionIntensity:F2}, bounces={RenderSettings.reflectionBounces}, custom={customRefl}");

            var allProbes = Resources.FindObjectsOfTypeAll<ReflectionProbe>();
            var probeEntries = new List<string>();
            foreach (var pr in allProbes)
            {
                if (pr == null || !pr.gameObject.scene.IsValid()) continue;
                probeEntries.Add($"{pr.name}(mode={pr.mode}, res={pr.resolution}, hdr={pr.hdr}, refresh={pr.refreshMode}, size={pr.size.x:F1}x{pr.size.y:F1}x{pr.size.z:F1}, enabled={pr.enabled})");
            }
            Debug.Log($"[BBHost-AdvGfx] ReflectionProbes(count={probeEntries.Count}): [{string.Join("; ", probeEntries)}]");

            var rtMatches = new List<string>();
            foreach (var rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
            {
                if (rt == null) continue;
                string n = (rt.name ?? "").ToLowerInvariant();
                bool isCube = (rt.dimension == UnityEngine.Rendering.TextureDimension.Cube);
                if (isCube || n.Contains("reflect") || n.Contains("mirror") || n.Contains("env") || n.Contains("cube") || n.Contains("water") || n.Contains("ssr"))
                {
                    rtMatches.Add($"{rt.name}({rt.width}x{rt.height}, dim={rt.dimension}, fmt={rt.format}, aa={rt.antiAliasing})");
                }
            }
            Debug.Log($"[BBHost-AdvGfx] ReflectionRTs(count={rtMatches.Count}): [{string.Join("; ", rtMatches)}]");

            Material sampleMerge = null;
            Material sampleWater = null;
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (m == null || m.shader == null) continue;
                string sn = m.shader.name;
                if (sampleMerge == null && sn == "Scene/SceneStandardMergeMaps") sampleMerge = m;
                else if (sampleWater == null && sn == "Game/WaterAdvance") sampleWater = m;
                if (sampleMerge != null && sampleWater != null) break;
            }
            LogReflectionMaterialProps("Scene/SceneStandardMergeMaps", sampleMerge);
            LogReflectionMaterialProps("Game/WaterAdvance", sampleWater);

            LogScenePlanarReflections();
        }

        private static void LogReflectionMaterialProps(string shaderLabel, Material mat)
        {
            if (mat == null)
            {
                Debug.Log($"[BBHost-AdvGfx] Mat[{shaderLabel}]: not loaded");
                return;
            }
            var sh = mat.shader;
            int count = sh.GetPropertyCount();
            var interesting = new List<string>();
            for (int i = 0; i < count; i++)
            {
                string pName = sh.GetPropertyName(i);
                var pType = sh.GetPropertyType(i);
                string pLow = pName.ToLowerInvariant();
                bool match = pLow.Contains("cube") || pLow.Contains("env") || pLow.Contains("reflect")
                    || pLow.Contains("rough") || pLow.Contains("metal") || pLow.Contains("smooth")
                    || pLow.Contains("planar");
                if (!match) continue;
                try
                {
                    if (pType == UnityEngine.Rendering.ShaderPropertyType.Texture)
                    {
                        var t = mat.GetTexture(pName);
                        interesting.Add($"{pName}={(t != null ? $"{t.name}({t.width}x{t.height}/{t.GetType().Name})" : "null")}");
                    }
                    else if (pType == UnityEngine.Rendering.ShaderPropertyType.Float || pType == UnityEngine.Rendering.ShaderPropertyType.Range)
                    {
                        interesting.Add($"{pName}={mat.GetFloat(pName):F3}");
                    }
                    else
                    {
                        interesting.Add($"{pName}({pType})");
                    }
                }
                catch { interesting.Add($"{pName}(err)"); }
            }
            Debug.Log($"[BBHost-AdvGfx] Mat[{shaderLabel}] '{mat.name}' props({count}, matched={interesting.Count}): [{string.Join(", ", interesting)}]");
        }

        private void LogScenePlanarReflections()
        {
            Type sprType = GetScenePlanarReflectionType();
            if (sprType == null)
            {
                Debug.Log("[BBHost-AdvGfx] ScenePlanarReflections(count=0): type not found");
                return;
            }

            UnityEngine.Object[] instances;
            try { instances = Resources.FindObjectsOfTypeAll(sprType); }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BBHost-AdvGfx] ScenePlanarReflections lookup error: {ex.Message}");
                return;
            }

            var validEntries = new List<string>();
            var fFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var obj in instances)
            {
                var mb = obj as MonoBehaviour;
                if (mb == null || mb.gameObject == null || !mb.gameObject.scene.IsValid()) continue;
                var fieldParts = new List<string>();
                foreach (var fi in sprType.GetFields(fFlags))
                {
                    var ft = fi.FieldType;
                    bool keep = ft.IsPrimitive
                        || ft == typeof(LayerMask)
                        || typeof(Texture).IsAssignableFrom(ft);
                    if (!keep) continue;
                    try
                    {
                        object val = fi.GetValue(mb);
                        string vStr;
                        if (val == null) vStr = "null";
                        else if (val is RenderTexture rt) vStr = $"{rt.name}({rt.width}x{rt.height}, fmt={rt.format}, aa={rt.antiAliasing})";
                        else if (val is Texture tx) vStr = $"{tx.name}({tx.width}x{tx.height}/{tx.GetType().Name})";
                        else if (val is LayerMask lm) vStr = $"0x{lm.value:X}";
                        else vStr = val.ToString();
                        fieldParts.Add($"{fi.Name}={vStr}");
                    }
                    catch { fieldParts.Add($"{fi.Name}=<err>"); }
                }
                validEntries.Add($"{mb.name}(enabled={mb.enabled}, active={mb.gameObject.activeInHierarchy}, fields=[{string.Join(", ", fieldParts)}])");
            }
            Debug.Log($"[BBHost-AdvGfx] ScenePlanarReflections(count={validEntries.Count}): [{string.Join("; ", validEntries)}]");
        }

        private void Update()
        {
            if (_debugEnabled)
            {
                _fpsAccum += Time.unscaledDeltaTime;
                _fpsFrames++;
                if (_fpsAccum >= 0.5f)
                {
                    _fpsValue = _fpsFrames / _fpsAccum;
                    _frameMsValue = (_fpsAccum * 1000f) / _fpsFrames;
                    _fpsAccum = 0f;
                    _fpsFrames = 0;
                }
                if (Input.GetKeyDown(KeyCode.F3))
                {
                    _debugOverlayVisible = !_debugOverlayVisible;
                }
            }
            EnforceDisplayModeIfReverted();
            if (_gfxWaterReflLevel > 0)
            {
                UpdateVisibleWaterPlanarReflections();
            }
            if (_debugEnabled && _advGfxWaterReflVerifyTimer > 0f)
            {
                _advGfxWaterReflVerifyTimer -= Time.unscaledDeltaTime;
                if (_advGfxWaterReflVerifyTimer <= 0f)
                {
                    _advGfxWaterReflVerifyTimer = -1f;
                    VerifyWaterPlanarReflections();
                }
            }
            PollAdvancedGraphicsDiagnostics();
            if (_luaEnv == null || _doStr == null) return;
            if (!_prefsLoaded)
            {
                _prefsLoaded = true;
                _sensX = Mathf.Clamp(PlayerPrefs.GetFloat("BB_3DSensX", 1.0f), 0.1f, 3.0f);
                _sensY = Mathf.Clamp(PlayerPrefs.GetFloat("BB_3DSensY", 1.0f), 0.1f, 3.0f);
                _zoomPinch = Mathf.Clamp(PlayerPrefs.GetFloat("BB_3DZoom", 5.2f), 1.5f, 12.0f);
            }
            UpdateSkillAimMouse();
            _fightEndPollTimer -= Time.unscaledDeltaTime;
            if (_fightEndPollTimer <= 0f)
            {
                _fightEndPollTimer = 0.25f;
                try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_check_prologue_auto_interact then _G._bb_check_prologue_auto_interact() end", "BBFightEndWatchdog", null }); } catch { }
            }
            bool actionCam = false;
            try
            {
                var acRet = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_is_3d_view_active and _G._bb_is_3d_view_active() or false", "BB3DActiveCheck", null }) as object[];
                actionCam = acRet != null && acRet.Length > 0 && acRet[0] is bool ab && ab;
            }
            catch { actionCam = PlayerPrefs.GetInt("BB_3DView", 0) == 1; }
            if (!actionCam)
            {
                ReleaseMb1AttackIfHeld();
                if (_actionCamLocked)
                {
                    _actionCamLocked = false;
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    SyncCursorModeForDisplay();
                    try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera_end then _G._bb_pan_camera_end() end", "BBActionCamEnd", null }); } catch { }
                    Debug.Log("[BBHost-3DView] Unlocked cursor (mode switched)");
                }
                else if (!Cursor.visible || Cursor.lockState != CursorLockMode.None)
                {
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    SyncCursorModeForDisplay();
                }
                _lastBlockReason = "";
                if (!Input.simulateMouseWithTouches) Input.simulateMouseWithTouches = true;

                if (Input.GetKeyDown(KeyCode.F) && Application.isFocused)
                {
                    try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_trigger_fight_npc_interact then _G._bb_trigger_fight_npc_interact() end", "BBFKeyInteract", null }); } catch { }
                }
                float prologueScroll = Input.mouseScrollDelta.y;
                if (Mathf.Abs(prologueScroll) > 0.01f && Application.isFocused &&
                    (EventSystem.current == null || !EventSystem.current.IsPointerOverGameObject()))
                {
                    try
                    {
                        _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_on_scroll_during_finger_guide then _G._bb_on_scroll_during_finger_guide() end", "BBFingerGuideScroll", null });
                        var pRet = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_is_prologue_active and _G._bb_is_prologue_active() or false", "BBPrologueZoomChk", null }) as object[];
                        if (pRet != null && pRet.Length > 0 && pRet[0] is bool inPrologue && inPrologue)
                        {
                            _zoomPinch = Mathf.Clamp(_zoomPinch - prologueScroll * 0.55f, 1.5f, 12.0f);
                            string zcmd = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "if _G._bb_set_prologue_zoom then _G._bb_set_prologue_zoom({0:F4}) end", _zoomPinch);
                            _doStr.Invoke(_luaEnv, new object[] { zcmd, "BBPrologueZoom", null });
                        }
                    }
                    catch { }
                }

                // Free View drag-to-pan (RMB anywhere, or LMB when not over UI)
                bool rmb = Input.GetMouseButton(1);
                bool lmbFree = Input.GetMouseButton(0) && (EventSystem.current == null || !EventSystem.current.IsPointerOverGameObject());
                bool wantDrag = (rmb || lmbFree) && Application.isFocused;
                if (wantDrag)
                {
                    bool freeView = false;
                    try
                    {
                        var ret = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_is_free_view_gameplay and _G._bb_is_free_view_gameplay() or false", "BBFreeViewCheck", null }) as object[];
                        freeView = ret != null && ret.Length > 0 && ret[0] is bool b && b;
                    }
                    catch { }

                    if (freeView)
                    {
                        if (!_freeViewPanning)
                        {
                            _freeViewPanning = true;
                        }
                        float dx = Input.GetAxis("Mouse X") * 18.0f * _sensX;
                        float dy = Input.GetAxis("Mouse Y") * 18.0f * _sensY;
                        if (Mathf.Abs(dx) > 0.001f || Mathf.Abs(dy) > 0.001f)
                        {
                            try
                            {
                                string cmd = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "if _G._bb_pan_free_view then _G._bb_pan_free_view({0:F4}, {1:F4}) end", dx, dy);
                                _doStr.Invoke(_luaEnv, new object[] { cmd, "BBFreeViewPan", null });
                            }
                            catch { }
                        }
                    }
                    else if (_freeViewPanning)
                    {
                        _freeViewPanning = false;
                        try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera_end then _G._bb_pan_camera_end() end", "BBFreeViewEnd", null }); } catch { }
                    }
                }
                else if (_freeViewPanning)
                {
                    _freeViewPanning = false;
                    try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera_end then _G._bb_pan_camera_end() end", "BBFreeViewEnd", null }); } catch { }
                }
                return;
            }

            if (_freeViewPanning)
            {
                _freeViewPanning = false;
                try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera_end then _G._bb_pan_camera_end() end", "BBFreeViewEnd", null }); } catch { }
            }

            bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            string blockReason = "";
            if (_autoRelockHoldFrames > 0)
            {
                _autoRelockHoldFrames--;
                blockReason = "auto_relock";
            }
            else if (altHeld) blockReason = "alt_held";
            else if (!Application.isFocused || !_hasFocus) blockReason = "unfocused";
            else
            {
                try
                {
                    var ret = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_get_gameplay_block_reason and _G._bb_get_gameplay_block_reason() or 'no_func'", "BBActionCamCheck", null }) as object[];
                    blockReason = (ret != null && ret.Length > 0 && ret[0] is string s) ? s : "no_ret";
                }
                catch { blockReason = "eval_err"; }
            }

            bool inGameplay = string.IsNullOrEmpty(blockReason);
            if (!inGameplay)
            {
                if (Application.isFocused && Mathf.Abs(Input.mouseScrollDelta.y) > 0.01f)
                {
                    try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_on_scroll_during_finger_guide then _G._bb_on_scroll_during_finger_guide() end", "BBFingerGuideScrollBlk", null }); } catch { }
                }
                if (blockReason == "timeline" || blockReason == "story" || blockReason == "ui=ui_timeline" || blockReason == "ui=story" ||
                    blockReason == "overlay=story" || blockReason == "overlay=ui_timeline" || blockReason == "overlay=ui_blackfade")
                {
                    _wasCutsceneBlocked = true;
                    _lastCutsceneBlockReason = blockReason;
                    _postCutsceneCheckTimer = 0f;
                }
            }
            if (!inGameplay && blockReason != _lastBlockReason)
            {
                _lastBlockReason = blockReason;
                if (blockReason != "not_in_game" && blockReason != "main_scene" && blockReason != "auto_relock")
                {
                    Debug.Log("[BBHost-3DView] Gameplay cursor lock blocked: " + blockReason);
                }
            }
            else if (inGameplay)
            {
                _lastBlockReason = "";
                if (_wasCutsceneBlocked)
                {
                    _wasCutsceneBlocked = false;
                    _postCutsceneCheckTimer = 1.5f;
                    try { _doStr.Invoke(_luaEnv, new object[] { "if Global and Global.camera then Global.camera._bb_tuned_cfg_id = nil end; _G._bb_cam_transition_pending = true", "BBCutsceneRetune", null }); } catch { }
                    LogCutsceneExitDiag(_lastCutsceneBlockReason);
                }
                if (_postCutsceneCheckTimer > 0f)
                {
                    _postCutsceneCheckTimer -= Time.unscaledDeltaTime;
                    if (_postCutsceneCheckTimer <= 0f)
                    {
                        try
                        {
                            var fr = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_check_post_cutscene_stuck and _G._bb_check_post_cutscene_stuck() or ''", "BBCutsceneUnstick", null }) as object[];
                            if (fr != null && fr.Length > 0 && fr[0] is string fx && !string.IsNullOrEmpty(fx))
                            {
                                Debug.Log("[BBHost-CutsceneDiag] Unstuck post-cutscene state: " + fx);
                                LogCutsceneExitDiag("post_unstick");
                            }
                        }
                        catch { }
                    }
                }
            }

            if (inGameplay)
            {
                if (!_actionCamLocked)
                {
                    _actionCamLocked = true;
                    _skipDeltaFrames = 2;
                    _pendingRelockFrames = 2; // multi-frame None -> Locked cycle so OS/Unity cursor lock resets cleanly
                    _postLockEnforceFrames = 12; // re-enforce SHOULDER + v_allow_rotation across delayed post-story coroutines
                    if (_pendingTransitionDiag)
                    {
                        _pendingTransitionDiag = false;
                        _transitionDiagTimer = 5.0f;
                        _transitionDiagAccum = 0.9f;
                    }
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    Input.simulateMouseWithTouches = false;
                    try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera then _G._bb_pan_camera(0, 0, true) end", "BB3DViewEngage", null }); } catch { }
                    Debug.Log("[BBHost-3DView] Locked cursor for 3D View");
                }
                else
                {
                    if (_pendingRelockFrames > 0)
                    {
                        _pendingRelockFrames--;
                        if (_pendingRelockFrames > 0)
                        {
                            if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                            if (!Cursor.visible) Cursor.visible = true;
                        }
                        else
                        {
                            Cursor.visible = false;
                            Cursor.lockState = CursorLockMode.Locked;
                            Input.simulateMouseWithTouches = false;
                        }
                    }
                    else if (Cursor.visible || Cursor.lockState != CursorLockMode.Locked)
                    {
                        Cursor.visible = false;
                        Cursor.lockState = CursorLockMode.Locked;
                        if (Input.simulateMouseWithTouches) Input.simulateMouseWithTouches = false;
                    }
                    if (_postLockEnforceFrames > 0)
                    {
                        _postLockEnforceFrames--;
                        try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera then _G._bb_pan_camera(0, 0, false) end", "BB3DViewEnforce", null }); } catch { }
                    }
                    else if (_pendingRelockFrames == 0)
                    {
                        try
                        {
                            var trRet = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_check_camera_transition and _G._bb_check_camera_transition() or false", "BB3DViewTrans", null }) as object[];
                            if (trRet != null && trRet.Length > 0 && trRet[0] is bool tr && tr)
                            {
                                _autoRelockHoldFrames = 6;
                                _pendingTransitionDiag = true;
                                ReleaseMb1AttackIfHeld();
                                _actionCamLocked = false;
                                Cursor.visible = true;
                                Cursor.lockState = CursorLockMode.None;
                                SyncCursorModeForDisplay();
                                Input.simulateMouseWithTouches = true;
                                try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera_end then _G._bb_pan_camera_end() end", "BB3DViewTransEnd", null }); } catch { }
                                Debug.Log("[BBHost-3DView] Unlocked cursor (auto-transition)");
                                return;
                            }
                        }
                        catch { }
                    }
                    if (_transitionDiagTimer > 0f)
                    {
                        _transitionDiagTimer -= Time.unscaledDeltaTime;
                        _transitionDiagAccum += Time.unscaledDeltaTime;
                        if (_transitionDiagAccum >= 1.0f)
                        {
                            _transitionDiagAccum = 0f;
                            string camDiag = "";
                            try
                            {
                                var dr = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_cam_diag_str and _G._bb_cam_diag_str() or ''", "BB3DViewDiag", null }) as object[];
                                if (dr != null && dr.Length > 0 && dr[0] is string ds) camDiag = ds;
                            }
                            catch { }
                            Debug.Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "[BBHost-3DView-Diag] lock={0} vis={1} mx={2:F3} my={3:F3} {4}",
                                Cursor.lockState, Cursor.visible, Input.GetAxis("Mouse X"), Input.GetAxis("Mouse Y"), camDiag));
                        }
                    }
                    if (Input.GetMouseButtonDown(0) && Cursor.lockState != CursorLockMode.Locked)
                    {
                        Cursor.visible = false;
                        Cursor.lockState = CursorLockMode.Locked;
                        Input.simulateMouseWithTouches = false;
                    }
                    if (_skipDeltaFrames > 0)
                    {
                        _skipDeltaFrames--;
                    }
                    else
                    {
                        float dx = Input.GetAxis("Mouse X") * 18.0f * _sensX;
                        float dy = Input.GetAxis("Mouse Y") * 18.0f * _sensY;
                        if (Mathf.Abs(dx) > 0.001f || Mathf.Abs(dy) > 0.001f)
                        {
                            try
                            {
                                string cmd = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "if _G._bb_pan_camera then _G._bb_pan_camera({0:F4}, {1:F4}) end", dx, dy);
                                _doStr.Invoke(_luaEnv, new object[] { cmd, "BBActionCamPan", null });
                            }
                            catch { }
                        }
                    }

                    if (Cursor.lockState == CursorLockMode.Locked)
                    {
                        float scroll = Input.mouseScrollDelta.y;
                        if (Mathf.Abs(scroll) > 0.01f)
                        {
                            bool inPrologueLock = false;
                            try
                            {
                                var pRet = _doStr.Invoke(_luaEnv, new object[] { "return _G._bb_is_prologue_active and _G._bb_is_prologue_active() or false", "BBPrologueScrollLockChk", null }) as object[];
                                inPrologueLock = pRet != null && pRet.Length > 0 && pRet[0] is bool pb && pb;
                            }
                            catch { }
                            if (!inPrologueLock)
                            {
                                _zoomPinch = Mathf.Clamp(_zoomPinch - scroll * 0.55f, 1.5f, 12.0f);
                                PlayerPrefs.SetFloat("BB_3DZoom", _zoomPinch);
                                try
                                {
                                    string zcmd = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                        "if _G._bb_on_scroll_during_finger_guide then _G._bb_on_scroll_during_finger_guide() end; if _G._bb_set_3d_zoom then _G._bb_set_3d_zoom({0:F4}) end", _zoomPinch);
                                    _doStr.Invoke(_luaEnv, new object[] { zcmd, "BB3DZoom", null });
                                }
                                catch { }
                            }
                        }
                        if (Input.GetMouseButtonDown(0))
                        {
                            _mb1AttackHeld = true;
                            try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_basic_attack_down then _G._bb_basic_attack_down() end", "BBMB1Down", null }); } catch { }
                        }
                        if (Input.GetMouseButtonUp(0) && _mb1AttackHeld)
                        {
                            _mb1AttackHeld = false;
                            try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_basic_attack_up then _G._bb_basic_attack_up() end", "BBMB1Up", null }); } catch { }
                        }
                    }
                    else
                    {
                        ReleaseMb1AttackIfHeld();
                    }
                }
            }
            else
            {
                ReleaseMb1AttackIfHeld();
                if (_actionCamLocked)
                {
                    _actionCamLocked = false;
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    SyncCursorModeForDisplay();
                    try { _doStr.Invoke(_luaEnv, new object[] { "if _G._bb_pan_camera_end then _G._bb_pan_camera_end() end", "BBActionCamEnd", null }); } catch { }
                    Debug.Log("[BBHost-3DView] Unlocked cursor (UI/Alt/Focus)");
                }
                if (!Input.simulateMouseWithTouches) Input.simulateMouseWithTouches = true;
            }
        }

        private void LateUpdate()
        {
            if (_actionCamLocked || (PlayerPrefs.GetInt("BB_3DView", 0) == 1 && string.IsNullOrEmpty(_lastBlockReason))) return;
            if (!Cursor.visible || Cursor.lockState != CursorLockMode.None)
            {
                if (!_loggedCursorOverride)
                {
                    _loggedCursorOverride = true;
                    Debug.LogWarning($"[BBHost-Cursor] Restoring overridden cursor (was visible={Cursor.visible}, lockState={Cursor.lockState})");
                }
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                SyncCursorModeForDisplay();
            }
        }

        private void OnGUI()
        {
            if (!_debugEnabled || !_debugOverlayVisible) return;
            if (Event.current == null || Event.current.type != EventType.Repaint) return;

            if (_debugBgTex == null)
            {
                _debugBgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _debugBgTex.SetPixel(0, 0, new Color(0.05f, 0.06f, 0.09f, 0.78f));
                _debugBgTex.Apply(false, true);
            }
            if (_debugBoxStyle == null)
            {
                _debugBoxStyle = new GUIStyle();
                _debugBoxStyle.normal.background = _debugBgTex;
                _debugBoxStyle.padding = new RectOffset(10, 10, 8, 8);
            }
            if (_debugTextStyle == null)
            {
                _debugTextStyle = new GUIStyle(GUI.skin.label);
                _debugTextStyle.fontSize = 13;
                _debugTextStyle.normal.textColor = new Color(0.92f, 0.96f, 1.0f, 1.0f);
                _debugTextStyle.richText = false;
                _debugTextStyle.wordWrap = false;
            }

            string modeStr = PlayerPrefs.GetInt("BB_DisplayMode", 0) == 0 ? "Borderless" : "Windowed";
            bool view3d = PlayerPrefs.GetInt("BB_3DView", 0) == 1;
            long monoMb = GC.GetTotalMemory(false) / 1048576L;
            string line1 = $"{_fpsValue:F1} FPS ({_frameMsValue:F1} ms)  |  Mono={monoMb} MB";
            string line2 = $"{Screen.width}x{Screen.height} {modeStr}  |  vSync={QualitySettings.vSyncCount}  |  {SystemInfo.graphicsDeviceType}";
            string text = view3d
                ? $"{line1}\n{line2}\n3D View: Zoom={_zoomPinch:F2}  Sens={_sensX:F1}/{_sensY:F1}  Cursor={Cursor.lockState}"
                : $"{line1}\n{line2}";

            Vector2 size = _debugTextStyle.CalcSize(new GUIContent(text));
            Rect boxRect = new Rect(10f, 10f, size.x + 20f, size.y + 14f);
            Rect labelRect = new Rect(20f, 17f, size.x + 4f, size.y + 4f);
            GUI.DrawTexture(boxRect, _debugBgTex);
            GUI.Label(labelRect, text, _debugTextStyle);
        }
    }
}
