using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace AirPodsUtility.Host.Core;

internal sealed record AppRelease(string Tag, long Bytes, string Digest)
{
    private const string Repository = "myhades/airpods-util";
    private const string Installer = "airpods-util-setup.exe";
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 2 << 20,
        DefaultRequestHeaders = { { "User-Agent", "AirPods-Utility" } }
    };

    internal static async Task<AppRelease?> Latest()
    {
        using var response = await Client.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var root = json.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!tag.StartsWith('v') || !Version.TryParse(tag.AsSpan(1), out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != $"v{version}") throw new InvalidDataException("Invalid stable version");
        string current = typeof(AppRelease).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var installed = Version.Parse(current.Split('-')[0]);
        if (version < installed || (version == installed && !current.Contains('-'))) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Installer) continue;
            string hash = asset.GetProperty("digest").GetString() ?? "";
            long bytes = asset.GetProperty("size").GetInt64();
            if (bytes is > 0 and <= 536870912 && hash.StartsWith("sha256:", StringComparison.Ordinal) &&
                hash.Length == 71 && hash[7..].All(Uri.IsHexDigit)) return new(tag, bytes, hash[7..]);
        }
        throw new InvalidDataException("Release is missing a verifiable installer");
    }

    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirPodsUtility", "updates");

    internal static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var file in Directory.EnumerateFiles(Folder, "*.exe"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) &&
                    File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug("updates", ex.Message); }
    }

    internal async Task Install(IProgress<int> progress, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        Directory.CreateDirectory(Folder);
        string file = Path.Combine(Folder, $"{Guid.NewGuid():N}.exe");
        try
        {
            using var response = await Client.GetAsync($"https://github.com/{Repository}/releases/download/{Tag}/{Installer}",
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                long total = 0;
                int percent = -1;
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += count;
                    if (total > Bytes) throw new InvalidDataException("Installer exceeds advertised size");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    int next = (int)(total * 100 / Bytes);
                    if (next != percent) progress.Report(percent = next);
                }
                if (total != Bytes) throw new InvalidDataException("Incomplete installer");
            }
            using var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var digest = await SHA256.HashDataAsync(locked, token).ConfigureAwait(false);
            if (!Convert.ToHexString(digest).Equals(Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installer checksum mismatch");
            token.ThrowIfCancellationRequested();
            using var installer = Process.Start(new ProcessStartInfo(file, "/SILENT /NORESTART /UPDATE=1") { UseShellExecute = true })
                ?? throw new IOException("Unable to start installer");
        }
        catch
        {
            File.Delete(file);
            throw;
        }
    }
}
