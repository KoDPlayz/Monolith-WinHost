using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlackBeaconLauncher;

internal sealed class LauncherConfig
{
    public string ApkPath { get; set; } = "";
    public string CdnPath { get; set; } = "";
    public string CriwarePath { get; set; } = "";
    public string OutPath { get; set; } = "";

    // New launcher preferences (backward-compatible with existing launcher_config.json)
    public bool AutoUpdateGame { get; set; } = true;
    public bool CloseOnLaunch { get; set; } = false;
    public bool LaunchDebug { get; set; } = false;
    public bool LaunchDirectX11 { get; set; } = false;
    public string InstalledGameVersion { get; set; } = "";
}

internal sealed class LocalVersionState
{
    [JsonPropertyName("game_version")]
    public string GameVersion { get; set; } = "";

    [JsonPropertyName("launcher_version")]
    public string LauncherVersion { get; set; } = "";

    [JsonPropertyName("last_checked_utc")]
    public string LastCheckedUtc { get; set; } = "";
}

internal sealed class RemoteManifest
{
    [JsonPropertyName("min_setup_version")]
    public string MinSetupVersion { get; set; } = "";

    [JsonPropertyName("game")]
    public RemoteGameAsset? Game { get; set; }

    [JsonPropertyName("launcher")]
    public RemoteLauncherAsset? Launcher { get; set; }

    // The Cerulean Eternity file updater program, for an install made before the installer put it into the kit.
    [JsonPropertyName("ce_updater")]
    public RemoteCeUpdaterAsset? CeUpdater { get; set; }
}

// The zip of the file updater program (its Python files), with the checksum the launcher checks before it unpacks anything.
internal sealed class RemoteCeUpdaterAsset
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

internal sealed class RemoteGameAsset
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("patch_url")]
    public string PatchUrl { get; set; } = "";

    [JsonPropertyName("patch_sha256")]
    public string PatchSha256 { get; set; } = "";

    [JsonPropertyName("patch_size")]
    public long PatchSize { get; set; }

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = "";
}

internal sealed class RemoteLauncherAsset
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("exe_url")]
    public string ExeUrl { get; set; } = "";

    [JsonPropertyName("exe_sha256")]
    public string ExeSha256 { get; set; } = "";

    [JsonPropertyName("exe_size")]
    public long ExeSize { get; set; }
}

internal sealed record DownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double BytesPerSecond);

internal sealed record UpdateCheckResult(
    bool Online,
    RemoteManifest? Manifest,
    bool LauncherUpdateAvailable,
    bool GameUpdateAvailable,
    string ErrorMessage);

internal static class VersionComparer
{
    /// <summary>
    /// Compares tags like "m8.2" vs "m8.3", "v1.1.0" vs "1.2.0", or "m8.2.1" vs "m8.10".
    /// Returns &gt;0 if a &gt; b, &lt;0 if a &lt; b, 0 if equal.
    /// </summary>
    public static int Compare(string? a, string? b)
    {
        string sa = (a ?? "").Trim();
        string sb = (b ?? "").Trim();

        if (sa.Length == 0 && sb.Length == 0) return 0;
        if (sa.Length == 0) return -1;
        if (sb.Length == 0) return 1;
        if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase)) return 0;

        var numsA = ExtractNumbers(sa);
        var numsB = ExtractNumbers(sb);

        if (numsA.Count > 0 && numsB.Count > 0)
        {
            int max = Math.Max(numsA.Count, numsB.Count);
            for (int i = 0; i < max; i++)
            {
                int va = i < numsA.Count ? numsA[i] : 0;
                int vb = i < numsB.Count ? numsB[i] : 0;
                if (va != vb) return va.CompareTo(vb);
            }
            return 0;
        }

        return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewer(string? candidate, string? current)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (string.IsNullOrWhiteSpace(current)) return true;
        return Compare(candidate, current) > 0;
    }

    private static List<int> ExtractNumbers(string raw)
    {
        var list = new List<int>();
        foreach (Match m in Regex.Matches(raw, @"\d+"))
        {
            if (int.TryParse(m.Value, out int n))
                list.Add(n);
        }
        return list;
    }
}
