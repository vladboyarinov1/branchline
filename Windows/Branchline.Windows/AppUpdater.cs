using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Branchline.Windows;

internal sealed record AppRelease(Version Version, Uri Archive, string Sha256, long Size);

internal static class AppUpdater
{
    private const string Repository = "vladboyarinov1/branchline";
    private const string StagePrefix = ".branchline-update-";
    private const long ArchiveLimit = 200 * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    internal static async Task<AppRelease?> CheckAsync(CancellationToken token)
    {
        var current = Assembly.GetEntryAssembly()?.GetName().Version;
        string? platform = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => null
        };
        if (platform is null || current is null) return null;
        var endpoint = new Uri($"https://api.github.com/repos/{Repository}/releases/latest");
        using var release = await ReadJsonAsync(endpoint, 256 * 1024, token);
        var meta = release.RootElement;
        string? tag = meta.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
            version.Revision >= 0 || version.Build < 0 || $"v{version}" != tag ||
            version <= new Version(current.Major, current.Minor, Math.Max(0, current.Build))) return null;

        var assetName = $"Branchline-Windows-{platform[4..]}.zip";
        var assets = meta.GetProperty("assets").EnumerateArray().ToArray();
        if (!assets.Any(asset => asset.GetProperty("name").GetString() == "Branchline-update.json")) return null;
        var root = $"https://github.com/{Repository}/releases/download/{tag}/";
        using var manifest = await ReadJsonAsync(new Uri(root + "Branchline-update.json"), 8 * 1024, token);
        if (manifest.RootElement.GetProperty("version").GetString() != version.ToString()) throw InvalidUpdate();
        var entry = manifest.RootElement.GetProperty("assets").GetProperty(platform);
        string? sha = entry.GetProperty("sha256").GetString();
        if (entry.GetProperty("name").GetString() != assetName || sha is null || sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            throw InvalidUpdate();
        var githubAsset = assets.SingleOrDefault(asset => asset.GetProperty("name").GetString() == assetName);
        if (githubAsset.ValueKind != JsonValueKind.Object ||
            !githubAsset.TryGetProperty("digest", out var digest) ||
            !string.Equals(digest.GetString(), $"sha256:{sha}", StringComparison.OrdinalIgnoreCase))
            throw InvalidUpdate();
        return new(version, new Uri(root + assetName), sha, githubAsset.GetProperty("size").GetInt64());
    }

    private static async Task<JsonDocument> ReadJsonAsync(Uri url, int limit, CancellationToken token)
    {
        using var response = await GetAsync(url, token);
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0) break;
            if (result.Length + read > limit) throw InvalidUpdate();
            result.Write(buffer, 0, read);
        }
        result.Position = 0;
        return await JsonDocument.ParseAsync(result, cancellationToken: token);
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || !string.IsNullOrEmpty(url.UserInfo) ||
                url.Host is not ("api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw InvalidUpdate();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Branchline", "1.0"));
            if (url.Host == "api.github.com")
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or
                    HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && response.Headers.Location is { } location)
                    url = new Uri(url, location);
                else response.EnsureSuccessStatusCode();
            }
        }
        throw InvalidUpdate();
    }

    internal static async Task<string> StageAsync(AppRelease release, IProgress<int> progress, CancellationToken token)
    {
        string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!string.Equals(Environment.ProcessPath, Path.Combine(install, "Branchline.exe"), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Open Branchline.exe from a writable installation folder to install updates.");
        CheckDirectory(install);
        string stage = Path.Combine(install, StagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string zip = Path.Combine(stage, "package.zip");
            using (var response = await GetAsync(release.Archive, token))
            {
                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = File.Open(zip, FileMode.CreateNew);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65_536];
                long total = 0;
                long length = response.Content.Headers.ContentLength ?? release.Size;
                int reported = -1;
                while (true)
                {
                    int read = await input.ReadAsync(buffer, token);
                    if (read == 0) break;
                    total += read;
                    if (total > ArchiveLimit) throw InvalidUpdate();
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    int percent = length > 0 ? (int)Math.Min(100, total * 100 / length) : 0;
                    if (percent != reported) { reported = percent; progress.Report(percent); }
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw InvalidUpdate();
            }

            progress.Report(100);
            await Task.Run(() =>
            {
                var payload = Directory.CreateDirectory(Path.Combine(stage, "payload")).FullName;
                Extract(zip, payload, token);
                File.Delete(zip);
                var expected = new[] { "Branchline.exe", "Branchline.dll", "Branchline.Core.dll", "Branchline.runtimeconfig.json", "Branchline.deps.json" };
                if (expected.Any(file => !File.Exists(Path.Combine(payload, file)))) throw InvalidUpdate();
                if (AssemblyName.GetAssemblyName(Path.Combine(payload, "Branchline.dll")).Version is not { } packaged ||
                    (packaged.Major, packaged.Minor, packaged.Build) != (release.Version.Major, release.Version.Minor, release.Version.Build))
                    throw InvalidUpdate();
                var helper = Directory.CreateDirectory(Path.Combine(stage, "helper")).FullName;
                foreach (var file in Directory.EnumerateFiles(install))
                {
                    var name = Path.GetFileName(file);
                    if (name.Equals("Branchline.exe", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(name) == ".dll" ||
                        name is "Branchline.deps.json" or "Branchline.runtimeconfig.json")
                        File.Copy(file, Path.Combine(helper, name));
                }
            }, token);
            return stage;
        }
        catch
        {
            CleanStage(stage);
            throw;
        }
    }

    internal static void Extract(string archive, string destination, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 256 || zip.Entries.Sum(entry => entry.Length) > ArchiveLimit) throw InvalidUpdate();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (name == "Branchline/") continue;
            if (!name.StartsWith("Branchline/", StringComparison.Ordinal)) throw InvalidUpdate();
            name = name["Branchline/".Length..];
            if (name.Length == 0 || name.Contains('/') || name.Contains(':') || name.Contains("..", StringComparison.Ordinal) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' ') ||
                !visited.Add(name) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000) throw InvalidUpdate();
            entry.ExtractToFile(Path.Combine(destination, name), overwrite: false);
        }
    }

    internal static void Launch(string stage) =>
        Start(Path.Combine(stage, "helper", "Branchline.exe"), ["--apply-release", Environment.ProcessId.ToString()]).Dispose();

    internal static async Task<int> ApplyAsync(int previousProcess)
    {
        var helper = new DirectoryInfo(AppContext.BaseDirectory);
        var stage = helper.Parent;
        var install = stage?.Parent;
        if (helper.Name != "helper" || stage is null || install is null || !IsStageName(stage.Name)) return 1;
        string exe = Path.Combine(install.FullName, "Branchline.exe");
        var replaced = new List<(string Target, string Backup, bool Existed)>();
        bool exited = false;
        Process? successor = null;
        try
        {
            CheckDirectory(stage.FullName);
            CheckDirectory(install.FullName);
            try
            {
                using var old = Process.GetProcessById(previousProcess);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                await old.WaitForExitAsync(timeout.Token);
            }
            catch (ArgumentException) { }
            exited = true;
            var payload = Path.Combine(stage.FullName, "payload");
            CheckDirectory(payload);
            var backup = Directory.CreateDirectory(Path.Combine(stage.FullName, "backup")).FullName;
            foreach (var source in Directory.EnumerateFiles(payload))
            {
                string name = Path.GetFileName(source);
                string target = Path.Combine(install.FullName, name);
                string original = Path.Combine(backup, name);
                if (File.Exists(target))
                {
                    if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) throw InvalidUpdate();
                    File.Move(target, original);
                    replaced.Add((target, original, true));
                }
                else replaced.Add((target, original, false));
                File.Move(source, target);
            }
            successor = Start(exe, ["--finish-release", stage.Name]);
            string ready = Path.Combine(stage.FullName, "ready");
            for (int attempt = 0; attempt < 180 && !successor.HasExited && !File.Exists(ready); attempt++)
                await Task.Delay(500);
            if (!File.Exists(ready)) throw new IOException("The new version could not start.");
            File.WriteAllText(Path.Combine(stage.FullName, "completed"), "");
            return 0;
        }
        catch
        {
            if (successor is { HasExited: false })
            {
                // A slow but live startup can still finish safely. Keep the saved copy until the next launch.
                return 1;
            }
            try
            {
                foreach (var item in Enumerable.Reverse(replaced))
                {
                    if (File.Exists(item.Target)) File.Delete(item.Target);
                    if (item.Existed) File.Move(item.Backup, item.Target);
                }
                if (exited) Start(exe, ["--update-failed"]).Dispose();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            return 1;
        }
        finally { successor?.Dispose(); }
    }

    internal static void MarkReady(string stageName)
    {
        if (!IsStageName(stageName)) return;
        var stage = Path.Combine(AppContext.BaseDirectory, stageName);
        if (Directory.Exists(stage))
        {
            CheckDirectory(stage);
            string temporary = Path.Combine(stage, "ready.tmp");
            File.WriteAllText(temporary, Environment.ProcessId.ToString());
            File.Move(temporary, Path.Combine(stage, "ready"), overwrite: true);
        }
    }

    internal static void VerifyPackage(string archive)
    {
        var staging = Directory.CreateTempSubdirectory("branchline-updater-test-");
        try { Extract(archive, staging.FullName, CancellationToken.None); }
        finally { CleanStage(staging.FullName); }
    }

    internal static void CleanCompletedUpdates()
    {
        try
        {
            foreach (var stage in Directory.EnumerateDirectories(AppContext.BaseDirectory, StagePrefix + "*"))
                if (IsStageName(Path.GetFileName(stage)) && File.Exists(Path.Combine(stage, "completed")))
                    CleanStage(stage);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void CleanStage(string stage)
    {
        try { CheckDirectory(stage); Directory.Delete(stage, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsStageName(string name) =>
        name.StartsWith(StagePrefix, StringComparison.Ordinal) && Guid.TryParseExact(name[StagePrefix.Length..], "N", out _);

    private static void CheckDirectory(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw InvalidUpdate();
    }

    private static Process Start(string executable, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false };
        foreach (string value in arguments) info.ArgumentList.Add(value);
        return Process.Start(info) ?? throw new IOException("Branchline could not start.");
    }

    private static IOException InvalidUpdate() => new("The downloaded update could not be verified.");
}
