using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace avmsoftware;

internal static class ToolUpdates
{
    internal record Tool(string Name, string Repo, string[] Files);
    internal record Package(Tool Tool, string Tag, string Current, Uri Url, long Size, string Hash, DateTime Published);
    internal record Check(Package? Update, string? Failed);

    private static readonly Tool[] Tools =
    [
        new("yt-dlp", "yt-dlp/yt-dlp", ["yt-dlp.exe"]),
        new("Deno", "denoland/deno", ["deno.exe"]),
        new("FFmpeg + FFprobe", "GyanD/codexffmpeg", ["ffmpeg.exe", "ffprobe.exe"])
    ];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AVM", "ToolUpdates");
    private static string Home(Tool tool) => Path.Combine(Root, tool.Files[0][..^4]);

    private static string? Active(Tool tool)
    {
        try
        {
            string home = Home(tool);
            string pointer = Path.Combine(home, "current");
            if (!File.Exists(pointer)) return null;
            string id = File.ReadAllText(pointer).Trim();
            if (!Guid.TryParseExact(id, "N", out _)) return null;
            string dir = Path.Combine(home, id);
            return tool.Files.All(f => File.Exists(Path.Combine(dir, f))) ? dir : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static string Resolve(string folder, string file)
    {
        var tool = Tools.Single(t => t.Files.Contains(file));
        return Path.Combine(Active(tool) ?? folder, file);
    }

    internal static Task<Check[]> CheckAsync() => Task.WhenAll(Tools.Select(CheckOne));

    private static async Task<Check> CheckOne(Tool tool)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{tool.Repo}/releases/latest");
            request.Headers.UserAgent.ParseAdd("Advanced-Video-Manager");
            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var release = json.RootElement;
            string tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!Regex.IsMatch(tag, @"\Av?\d+\.\d+(\.\d+)?\z") ||
                release.GetProperty("prerelease").GetBoolean() || release.GetProperty("draft").GetBoolean())
                throw new InvalidDataException();
            string asset = tool.Files[0] switch
            {
                "deno.exe" => "deno-x86_64-pc-windows-msvc.zip",
                "ffmpeg.exe" => $"ffmpeg-{tag}-essentials_build.zip",
                _ => "yt-dlp.exe"
            };
            var file = release.GetProperty("assets").EnumerateArray().Single(f => f.GetProperty("name").GetString() == asset);
            var url = new Uri($"https://github.com/{tool.Repo}/releases/download/{tag}/{asset}");
            string digest = file.GetProperty("digest").GetString() ?? "";
            long size = file.GetProperty("size").GetInt64();
            if (file.GetProperty("browser_download_url").GetString() != url.AbsoluteUri ||
                !Regex.IsMatch(digest, @"\Asha256:[a-fA-F0-9]{64}\z") || size is <= 0 or > 400_000_000)
                throw new InvalidDataException();
            var published = release.GetProperty("published_at").GetDateTime().ToUniversalTime();
            var package = new Package(tool, tag, "", url, size, digest[7..], published);
            string current = Installed(tool);
            return new(IsNewer(package, current) ? package with { Current = current } : null, null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return new(null, tool.Name);
        }
    }

    private static string Installed(Tool tool)
    {
        string? active = Active(tool);
        if (active != null) return File.ReadAllText(Path.Combine(active, "version")).Trim();
        string folder = Path.Combine(AppContext.BaseDirectory, "Tools");
        if (!MediaTools.HasTools(folder) && MediaTools.ExternalFolder is { } external)
            folder = external;
        string path = Path.Combine(folder, tool.Files[0]);
        if (tool.Files.Any(f => !File.Exists(Path.Combine(folder, f)))) return "";
        if (tool.Files.Length == 1)
            return FileVersionInfo.GetVersionInfo(path).FileVersion ?? throw new InvalidDataException();

        // Read the embedded Gyan build identifier without launching a local executable at startup.
        using var input = File.OpenRead(path);
        byte[] buffer = new byte[131072];
        int carry = 0, count;
        while ((count = input.Read(buffer, carry, buffer.Length - carry)) > 0)
        {
            var data = buffer.AsSpan(0, carry + count);
            int end = data.IndexOf("-essentials_build-www.gyan.dev"u8);
            if (end >= 0)
            {
                string prefix = System.Text.Encoding.ASCII.GetString(data[..end]);
                var match = Regex.Match(prefix, @"(\d{4}-\d\d-\d\d)-git-[a-f0-9]+\z|(\d+\.\d+(?:\.\d+)?)\z");
                if (match.Success) return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            }
            carry = Math.Min(96, data.Length);
            data[^carry..].CopyTo(buffer);
        }
        throw new InvalidDataException();
    }

    private static bool IsNewer(Package package, string current)
    {
        if (current.Length == 0) return true;
        if (DateTime.TryParseExact(current, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var build))
            return package.Published.Date > build;
        return Version.Parse(package.Tag.TrimStart('v')) > Version.Parse(current.TrimStart('v'));
    }

    internal static async Task InstallAsync(Package package, IProgress<long> progress, CancellationToken token)
    {
        var tool = package.Tool;
        string home = Home(tool);
        Directory.CreateDirectory(home);
        using var gate = new FileStream(Path.Combine(home, "update.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!IsNewer(package, Installed(tool))) return;
        string id = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(home, id);
        string archive = Path.Combine(dir, "download");
        string pointer = Path.Combine(home, id + ".tmp");
        bool committed = false;
        Directory.CreateDirectory(dir);
        try
        {
            await Download(package, archive, progress, token);
            if (tool.Files[0] == "yt-dlp.exe")
                File.Move(archive, Path.Combine(dir, tool.Files[0]));
            else
            {
                using var zip = ZipFile.OpenRead(archive);
                foreach (string file in tool.Files)
                {
                    var entry = zip.Entries.Single(e => e.Name == file);
                    if (entry.Length is <= 0 or > 450_000_000) throw new InvalidDataException();
                    // Never use an archive-provided path as a destination.
                    await using var reader = entry.Open();
                    await using var writer = File.Create(Path.Combine(dir, file));
                    await reader.CopyToAsync(writer, token);
                    if (writer.Length != entry.Length) throw new InvalidDataException();
                }
            }
            File.Delete(archive);
            foreach (string file in tool.Files)
                await Verify(Path.Combine(dir, file), package.Tag, token);
            await File.WriteAllTextAsync(Path.Combine(dir, "version"), package.Tag, token);
            await File.WriteAllTextAsync(pointer, id, token);
            token.ThrowIfCancellationRequested();
            string? previous = Active(tool);
            File.Move(pointer, Path.Combine(home, "current"), true);
            committed = true;
            if (previous != null) Clean(previous, tool);
        }
        finally
        {
            if (!committed)
            {
                Clean(dir, tool);
                File.Delete(pointer);
            }
        }
    }

    private static void Clean(string dir, Tool tool)
    {
        try
        {
            foreach (string name in tool.Files.Concat(["version", "download"]))
                File.Delete(Path.Combine(dir, name));
            Directory.Delete(dir, false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task Download(Package package, string path, IProgress<long> progress, CancellationToken token)
    {
        using var response = await Http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(path);
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[131072];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > package.Size) throw new InvalidDataException();
            checksum.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            progress.Report(total);
        }
        if (total != package.Size || !Convert.ToHexString(checksum.GetHashAndReset()).Equals(package.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    private static async Task Verify(string path, string tag, CancellationToken token)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (name == "yt-dlp") start.ArgumentList.Add("--ignore-config");
        start.ArgumentList.Add(name is "ffmpeg" or "ffprobe" ? "-version" : "--version");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            string first = (await output).Split('\n')[0].Trim();
            string version = tag.TrimStart('v');
            bool matches = name switch
            {
                "yt-dlp" => first == version,
                "deno" => first.StartsWith("deno " + version + " ", StringComparison.Ordinal),
                _ => first.StartsWith(name + " version " + version + "-", StringComparison.Ordinal)
            };
            if (process.ExitCode != 0 || !matches) throw new InvalidDataException();
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
}
