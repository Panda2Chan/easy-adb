using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace EasyAdb.Core;

public sealed record AppFace(string PackageName, string? Label, string? IconDataUrl);

public partial class AdbClient
{
    private static readonly Regex ApkPathPattern = new(@"\A/[A-Za-z0-9_./~=@+-]+\.apk\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task<IReadOnlyList<AppFace>> AppFacesAsync(string serial, string packages, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        var names = packages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length is 0 or > 6 || names.Any(name => !PackageNamePattern().IsMatch(name)))
            throw new ArgumentException("应用标识无效。");
        var faces = new List<AppFace>(names.Length);
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            faces.Add(await ReadFaceAsync(serial, name, ct).ConfigureAwait(false));
        }
        return faces;
    }

    private async Task<AppFace> ReadFaceAsync(string serial, string packageName, CancellationToken ct)
    {
        string? label = null;
        string? icon = null;
        try
        {
            var dump = await RunOnDeviceAsync(serial, ["shell", "dumpsys", "package", packageName], ct, true).ConfigureAwait(false);
            label = LiteralLabel(dump.ExitCode == 0 ? dump.Output : "");
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 名称读取失败时仍返回包名，由界面显示占位图标。 */ }
        try
        {
            var badge = await ReadBadgingAsync(serial, packageName, ct).ConfigureAwait(false);
            if (badge.Label is not null) label = badge.Label;
            icon = badge.Icon;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 图标提取失败不影响列表。 */ }
        return new(packageName, label, icon);
    }

    private async Task<(string? Label, string? Icon)> ReadBadgingAsync(string serial, string packageName, CancellationToken ct)
    {
        var aapt = FindAapt2();
        if (aapt is null) return (null, null);
        var paths = await RunOnDeviceAsync(serial, ["shell", "pm", "path", packageName], ct, true).ConfigureAwait(false);
        var lines = Lines(paths.Output);
        if (paths.ExitCode != 0 || paths.Error.Length > 0 || lines.Length == 0) return (null, null);
        var remote = lines.Select(line => line.StartsWith("package:", StringComparison.Ordinal) ? line[8..] : "")
            .FirstOrDefault(path => path.EndsWith("/base.apk", StringComparison.Ordinal) && ApkPathPattern.IsMatch(path))
            ?? lines.Select(line => line.StartsWith("package:", StringComparison.Ordinal) ? line[8..] : "")
                .FirstOrDefault(ApkPathPattern.IsMatch);
        if (remote is null) return (null, null);
        var quoted = "'" + remote.Replace("'", "'\\''") + "'";
        var stat = await RunOnDeviceAsync(serial, ["shell", "stat", "-c", "%s", quoted], ct, true).ConfigureAwait(false);
        if (stat.ExitCode != 0 || !long.TryParse(Lines(stat.Output).FirstOrDefault(), out var bytes) || bytes is <= 0 or > 48L << 20)
            return (null, null);
        var local = Path.Combine(Path.GetTempPath(), "easy-adb-" + Guid.NewGuid().ToString("n") + ".apk");
        try
        {
            var pull = await RunAsync(["-s", serial, "pull", remote, local], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (pull.ExitCode != 0 || !File.Exists(local)) return (null, null);
            var badging = await RunToolAsync(aapt, ["dump", "badging", local], ct).ConfigureAwait(false);
            var label = PreferredLabel(badging);
            var entry = PreferredIcon(badging);
            return (label, entry is null ? null : IconDataUrl(local, entry));
        }
        finally
        {
            try { File.Delete(local); } catch { /* 临时包删除失败不影响下一次读取。 */ }
        }
    }

    internal static string? LiteralLabel(string dump)
    {
        foreach (var line in dump.Split('\n'))
        {
            var trimmed = line.Trim();
            const string key = "nonLocalizedLabel=";
            if (!trimmed.Contains(key, StringComparison.Ordinal)) continue;
            var value = trimmed[(trimmed.IndexOf(key, StringComparison.Ordinal) + key.Length)..].Trim();
            if (value is not ("" or "null")) return value;
        }
        return null;
    }

    internal static string? PreferredLabel(string badging)
    {
        string? fallback = null;
        foreach (var line in badging.Split('\n'))
        {
            var zh = Quoted(line, "application-label-zh-CN");
            if (zh is not null) return zh;
            fallback ??= Quoted(line, "application-label");
        }
        return fallback;
    }

    internal static string? PreferredIcon(string badging)
    {
        string? any = null;
        var best = -1;
        foreach (var line in badging.Split('\n'))
        {
            var match = Regex.Match(line, @"\Aapplication-icon-(\d+):'([^']+)'");
            if (!match.Success) continue;
            any ??= match.Groups[2].Value;
            if (int.TryParse(match.Groups[1].Value, out var density) && density > best && density <= 480)
            {
                best = density;
                any = match.Groups[2].Value;
            }
        }
        return SafeEntry(any);
    }

    private static string? IconDataUrl(string apk, string entry)
    {
        using var zip = ZipFile.OpenRead(apk);
        var item = zip.GetEntry(entry);
        if (item is null || item.Length is <= 0 or > 256 * 1024) return null;
        using var stream = item.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var mime = entry.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp"
            : entry.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || entry.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg"
            : "image/png";
        return "data:" + mime + ";base64," + Convert.ToBase64String(memory.ToArray());
    }

    private static string? FindAapt2()
    {
        foreach (var candidate in new[]
        {
            Environment.GetEnvironmentVariable("AAPT2_PATH"),
            Path.Combine(AppContext.BaseDirectory, "package-tools", "aapt2.exe"),
            Path.Combine(AppContext.BaseDirectory, "aapt2.exe"),
        })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task<string> RunToolAsync(string file, string[] args, CancellationToken ct)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        process.Start();
        var error = process.StandardError.ReadToEndAsync(ct);
        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await error.ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode == 0 ? output : "";
    }

    private static string? Quoted(string line, string key)
    {
        var prefix = key + ":'";
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith('\'')) return null;
        var value = line[prefix.Length..^1].Replace("\\'", "'").Trim();
        return value.Length == 0 ? null : value;
    }

    private static string? SafeEntry(string? entry) =>
        entry is not null && Regex.IsMatch(entry, @"\A[A-Za-z0-9_./+-]+\.(?:png|webp|jpg|jpeg)\z") && !entry.Contains("..")
            ? entry : null;
}
