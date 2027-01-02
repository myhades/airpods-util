using System.Diagnostics;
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

    // Compare the numeric version first, then beta.N < rc.N < stable.
    private static (Version Number, int Stage, int Sequence)? ParseTag(string? tag)
    {
        if (tag == null || !tag.StartsWith('v')) return null;
        string[] fields = tag[1..].Split('-', 2);
        if (!Version.TryParse(fields[0], out var version) || version.Build < 0 ||
            version.Revision >= 0 || version.ToString() != fields[0]) return null;
        if (fields.Length == 1) return (version, 2, 0);
        var suffix = System.Text.RegularExpressions.Regex.Match(fields[1], @"\A(beta|rc)\.([1-9][0-9]{0,5})\z");
        if (!suffix.Success) return null;
        return (version, suffix.Groups[1].Value == "rc" ? 1 : 0,
            int.Parse(suffix.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static async Task<AppRelease?> Latest(bool includeBeta)
    {
        string current = typeof(AppRelease).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var best = ParseTag("v" + current) ?? throw new InvalidDataException("Invalid installed version");
        AppRelease? candidate = null;
        const int pageSize = 30;
        for (int page = 1; ; page++)
        {
            using var response = await Client.GetAsync($"https://api.github.com/repos/{Repository}/releases?per_page={pageSize}&page={page}");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            foreach (var release in json.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean()) continue;
                string tag = release.GetProperty("tag_name").GetString() ?? "";
                if (ParseTag(tag) is not { } parsed || parsed.CompareTo(best) <= 0) continue;
                if (!includeBeta && (parsed.Stage != 2 || release.GetProperty("prerelease").GetBoolean())) continue;
                best = parsed;
                candidate = InstallerAsset(release, tag);
            }
            if (json.RootElement.GetArrayLength() < pageSize) return candidate;
        }
    }

    private static AppRelease InstallerAsset(JsonElement root, string tag)
    {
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
