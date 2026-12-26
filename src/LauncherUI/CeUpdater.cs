using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BlackBeaconLauncher;

// What the update check found: whether any of the game's files is behind, which release it would bring, how much it downloads and its notes.
// Error is empty when the check worked; a failed check leaves the game playable (an offline player must still be able to start it).
internal sealed record CeUpdateStatus(bool Available, string Latest, double Megabytes, string Notes, string Error);

// The Cerulean Eternity in-game updater, as the PC launcher uses it: the launcher does not know the update format itself, it runs the updater program
// that the installer puts into the kit (scripts\ce_update\updrun.py, with the embedded Python) and reads the lines that program prints.
// Why a program and not C# code: the signed index, the step files and the apply logic are the same Python modules every other target is built and tested with.
internal static class CeUpdater
{
    // Where the updater program is, relative to the launcher's folder. A kit made before the updater existed does not have it, and then no update is offered.
    private const string ProgramPath = @"scripts\ce_update\updrun.py";

    // The folder under the game folder that holds the game's bundles, which are the files the updater tracks.
    private const string BundleFolder = @"BBWinHost_Data\StreamingAssets\assetbundles";

    // The words the program prints in front of each value (see the top of updrun.py).
    private const string KeyStatus = "STATUS ";
    private const string KeyNotes = "NOTES ";
    private const string KeyProgress = "PROGRESS ";
    private const string KeyError = "ERROR ";

    // The files of the updater program, which is all the zip of the manifest's ce_updater entry may contain.
    // updrun.py is written last, because its presence is what IsInstalled looks for and a half unpacked folder must not count as installed.
    private static readonly string[] ProgramFiles = { "chunkdelta.py", "updsign.py", "updstep.py", "updrelease.py", "updapply.py", "updrun.py" };

    // The updater program is only added to an install that the Cerulean Eternity installer made, never to a plain Monolith install.
    // The installer leaves both the APK path and the CDN path of the launcher's settings empty on purpose (it deletes the files it patched), whereas the launcher's own
    // Setup page stores both, so empty paths next to an installed game are what tells the two apart.
    public static bool LooksLikeCeInstall(LauncherConfig config) =>
        config.ApkPath.Length == 0 && config.CdnPath.Length == 0 && config.InstalledGameVersion.Length > 0;

    // Puts the updater program into an install made before the installer carried it: downloads the zip the manifest names, checks its SHA-256, and unpacks exactly the known files.
    // Returns true when the program is there afterwards. It never throws and changes nothing for an install that is not the installer's, that has no embedded Python, or when offline,
    // because a missing updater only means no file updates are offered, which is how such an install behaved before.
    public static async Task<bool> EnsureInstalledAsync(string rootDir, RemoteCeUpdaterAsset? asset, LauncherConfig config)
    {
        if (IsInstalled(rootDir)) return true;
        if (asset == null || asset.Url.Length == 0 || asset.Sha256.Length == 0) return false;
        if (!LooksLikeCeInstall(config)) return false;
        if (!File.Exists(Path.Combine(rootDir, "python_embed", "python.exe"))) return false;

        string zipPath = Path.Combine(Path.GetTempPath(), "CE_Updater.zip");
        try
        {
            await UpdateService.DownloadAndVerifyAsync(asset.Url, asset.Sha256, zipPath, null, CancellationToken.None);
            string folder = Path.GetDirectoryName(Path.Combine(rootDir, ProgramPath))!;
            Directory.CreateDirectory(folder);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (string name in ProgramFiles)
                {
                    // Looked up by its file name only, so a zip entry can never name a path outside the folder.
                    ZipArchiveEntry? entry = zip.GetEntry(name);
                    if (entry == null) return false;
                    entry.ExtractToFile(Path.Combine(folder, name), true);
                }
            }
            return IsInstalled(rootDir);
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(zipPath); } catch (IOException) { }
        }
    }

    // True when this kit carries the updater, so the launcher knows whether a check can be made at all.
    public static bool IsInstalled(string rootDir) => File.Exists(Path.Combine(rootDir, ProgramPath));

    // Checks whether the game in `gameDir` is behind the published release; never throws, a problem comes back in Error.
    public static async Task<CeUpdateStatus> CheckAsync(string rootDir, string gameDir)
    {
        var lines = new List<string>();
        int code = await RunAsync(rootDir, "check", gameDir, lines.Add);
        string error = Find(lines, KeyError);
        if (code != 0 || error.Length > 0)
            return new CeUpdateStatus(false, "", 0, "", error.Length > 0 ? error : "the update check failed");

        string status = Find(lines, KeyStatus);
        if (!status.StartsWith("update ", StringComparison.Ordinal))
            return new CeUpdateStatus(false, "", 0, "", "");

        // The status reads "update <release> <megabytes>".
        string[] parts = status.Split(' ');
        double.TryParse(parts.Length > 2 ? parts[2] : "0", NumberStyles.Float, CultureInfo.InvariantCulture, out double megabytes);
        return new CeUpdateStatus(true, parts.Length > 1 ? parts[1] : "", megabytes, Find(lines, KeyNotes), "");
    }

    // Brings the game's files up to date, reporting (fraction, text) as the updater prints its progress; returns the error text, or "" when it worked.
    public static async Task<string> ApplyAsync(string rootDir, string gameDir, Action<double, string> progress)
    {
        var lines = new List<string>();
        int code = await RunAsync(rootDir, "apply", gameDir, line =>
        {
            lines.Add(line);
            if (!line.StartsWith(KeyProgress, StringComparison.Ordinal)) return;

            // A progress line reads "PROGRESS <fraction> <text>".
            string[] parts = line.Substring(KeyProgress.Length).Split(new[] { ' ' }, 2);
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double fraction))
                progress(fraction, parts.Length > 1 ? parts[1] : "");
        });
        string error = Find(lines, KeyError);
        if (error.Length > 0) return error;
        return code == 0 && Find(lines, KeyStatus) == "done" ? "" : "the update did not finish";
    }

    // The value of the last line that starts with `key`, or "" when there is none.
    private static string Find(List<string> lines, string key)
    {
        for (int i = lines.Count - 1; i >= 0; i--)
            if (lines[i].StartsWith(key, StringComparison.Ordinal))
                return lines[i].Substring(key.Length).Trim();
        return "";
    }

    // Runs the updater program with the kit's embedded Python and hands each line it prints to `onLine`; returns its exit code, or -1 when it could not be started.
    // "-I" keeps the program from reading any Python settings of the machine, so a player's own Python cannot change what it does.
    private static async Task<int> RunAsync(string rootDir, string command, string gameDir, Action<string> onLine)
    {
        string python = Path.Combine(rootDir, "python_embed", "python.exe");
        string program = Path.Combine(rootDir, ProgramPath);
        if (!File.Exists(python) || !File.Exists(program)) return -1;

        var info = new ProcessStartInfo(python)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("-I");
        info.ArgumentList.Add(program);
        info.ArgumentList.Add(command);
        info.ArgumentList.Add("--game-dir");
        info.ArgumentList.Add(Path.Combine(gameDir, BundleFolder));

        try
        {
            using var process = Process.Start(info);
            if (process == null) return -1;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                onLine(line);
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is IOException || ex is System.ComponentModel.Win32Exception)
        {
            onLine(KeyError + ex.Message);
            return -1;
        }
    }
}
