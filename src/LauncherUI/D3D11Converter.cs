using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BlackBeaconLauncher;

internal static class D3D11Converter
{
    public const string ConverterZipUrl =
        "https://github.com/KoDPlayz/Monolith-WinHost/releases/latest/download/D3D11_Converter.zip";

    private const string ReadyFileName = ".d3d11_ready";
    private const string ShaderRelPath = @"BBWinHost_Data\StreamingAssets\assetbundles\shader.ab";
    private const long MinD3D11ShaderSize = 20_000_000;

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MonolithWinHostLauncher");
        client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        return client;
    }

    public static bool IsReady(string gameDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
                return false;
            string readyFile = Path.Combine(gameDir, ReadyFileName);
            string shaderAb = Path.Combine(gameDir, ShaderRelPath);
            if (!File.Exists(readyFile) || !File.Exists(shaderAb))
                return false;
            return new FileInfo(shaderAb).Length > MinD3D11ShaderSize;
        }
        catch
        {
            return false;
        }
    }

    public static bool AreToolsInstalled(string rootDir)
    {
        string glslang = Path.Combine(rootDir, "tools", "d3d11_shaders", "glslangValidator.exe");
        string script = Path.Combine(rootDir, "scripts", "convert_existing_d3d11.py");
        return File.Exists(glslang) && File.Exists(script);
    }

    public static async Task<(bool Ok, string Error)> EnsureToolsAsync(
        string rootDir,
        Action<string, int> onProgress,
        CancellationToken ct = default)
    {
        if (AreToolsInstalled(rootDir))
            return (true, "");

        string tempZip = Path.Combine(Path.GetTempPath(), $"D3D11_Converter_{Guid.NewGuid():N}.zip");
        try
        {
            onProgress("Downloading DirectX 11 converter tools...", 2);
            using (var resp = await Http.GetAsync(ConverterZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                    return (false, $"Failed to download D3D11_Converter.zip: HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");

                long total = resp.Content.Headers.ContentLength ?? -1;
                long got = 0;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                byte[] buf = new byte[81920];
                int n;
                while ((n = await netStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    got += n;
                    if (total > 0)
                    {
                        int pct = 2 + (int)Math.Min(10, (got * 10) / total);
                        onProgress($"Downloading DirectX 11 converter tools ({got / (1024 * 1024.0):0.0} / {total / (1024 * 1024.0):0.0} MB)...", pct);
                    }
                }
            }

            onProgress("Extracting DirectX 11 converter tools...", 12);
            string sitePkg = Path.Combine(rootDir, "python_embed", "Lib", "site-packages");
            bool hasEmbedPy = Directory.Exists(Path.Combine(rootDir, "python_embed"));
            string rootFull = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            using (var zip = ZipFile.OpenRead(tempZip))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    string rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    string destPath;
                    if (rel.StartsWith(@"site-packages\", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!hasEmbedPy)
                            continue;
                        string sub = rel.Substring(@"site-packages\".Length);
                        destPath = Path.GetFullPath(Path.Combine(sitePkg, sub));
                    }
                    else if (rel.StartsWith(@"tools\", StringComparison.OrdinalIgnoreCase) ||
                             rel.StartsWith(@"scripts\", StringComparison.OrdinalIgnoreCase))
                    {
                        destPath = Path.GetFullPath(Path.Combine(rootDir, rel));
                    }
                    else
                    {
                        continue;
                    }

                    if (!destPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                        continue; // Zip Slip guard

                    string? dir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }

            if (!AreToolsInstalled(rootDir))
                return (false, "D3D11_Converter.zip extracted, but required converter files were missing.");

            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to install D3D11 converter tools: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public static async Task<(bool Ok, string Error)> RunAsync(
        string rootDir,
        string gameDir,
        Action<string, int> onProgress,
        CancellationToken ct = default)
    {
        string pythonExe = Path.Combine(rootDir, "python_embed", "python.exe");
        bool isEmbed = File.Exists(pythonExe);
        if (!isEmbed)
            pythonExe = "python";

        string scriptPath = Path.Combine(rootDir, "scripts", "convert_existing_d3d11.py");
        if (!File.Exists(scriptPath))
            return (false, $"Converter script not found: {scriptPath}");

        var psi = new ProcessStartInfo(pythonExe)
        {
            WorkingDirectory = rootDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (isEmbed)
            psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--game-dir");
        psi.ArgumentList.Add(gameDir);

        onProgress("Starting DirectX 11 conversion...", 14);

        string lastError = "";
        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
                return (false, "Failed to launch Python converter process.");

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    string? line;
                    while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            lastError = line.Trim();
                    }
                }
                catch { }
            }, ct);

            string? outLine;
            while ((outLine = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                string trimmed = outLine.Trim();
                if (trimmed.StartsWith("PROGRESS:textures:", StringComparison.Ordinal))
                {
                    string fracStr = trimmed.Substring("PROGRESS:textures:".Length);
                    string[] parts = fracStr.Split('/');
                    if (parts.Length == 2 &&
                        int.TryParse(parts[0], out int done) &&
                        int.TryParse(parts[1], out int total) &&
                        total > 0)
                    {
                        int pct = 15 + (int)Math.Min(65, (done * 65L) / total);
                        onProgress($"Converting textures for DirectX 11 ({done:N0} / {total:N0})...", pct);
                    }
                }
                else if (trimmed.Equals("PROGRESS:shaders:start", StringComparison.Ordinal))
                {
                    onProgress("Compiling DirectX 11 shaders (shader.ab)...", 82);
                }
                else if (trimmed.Equals("PROGRESS:shaders:done", StringComparison.Ordinal))
                {
                    onProgress("Finalizing DirectX 11 conversion...", 98);
                }
                else if (trimmed.StartsWith("ERROR:", StringComparison.Ordinal))
                {
                    lastError = trimmed.Substring("ERROR:".Length).Trim();
                }
            }

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
                return (false, string.IsNullOrWhiteSpace(lastError) ? $"Converter exited with code {proc.ExitCode}." : lastError);

            if (!IsReady(gameDir))
                return (false, "Conversion finished, but .d3d11_ready or upgraded shader.ab was not found.");

            onProgress("DirectX 11 conversion complete!", 100);
            return (true, "");
        }
        catch (OperationCanceledException)
        {
            return (false, "DirectX 11 conversion was cancelled.");
        }
        catch (Exception ex)
        {
            return (false, $"DirectX 11 conversion failed: {ex.Message}");
        }
    }
}
