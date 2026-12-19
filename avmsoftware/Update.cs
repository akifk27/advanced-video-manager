using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace avmsoftware;

public partial class MainWindow
{
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromMinutes(5) };
    private const string LegacyInstallerName = "AVM-Setup-x64.exe";
    private (Uri Uri, string Hash, long Size, Version Version)? pendingUpdate;

    private ToolUpdates.Package[] toolUpdates = [];
    private string appResult = "";
    private string toolFailures = "";

    private async Task CheckForUpdateAsync(bool manual = false)
    {
        if (!UpdateButton.IsEnabled) return;
        UpdateButton.IsEnabled = false;
        UpdateButton.Content = AvmLanguage.Text("Güncelleme aranıyor…", "Checking for updates…");
        try
        {
            var checks = ToolUpdates.CheckAsync();
            await CheckAppAsync();
            var results = await checks;
            toolUpdates = results.Select(c => c.Update).OfType<ToolUpdates.Package>().ToArray();
            toolFailures = string.Join(", ", results.Select(c => c.Failed).OfType<string>());
        }
        finally
        {
            UpdateButton.IsEnabled = true;
            RefreshUpdateButton();
        }
        if (manual && IsLoaded && pendingUpdate == null && toolUpdates.Length == 0)
            ShowAvmNotice(Title, UpdateSummary(), AvmLanguage.Text("Kapat", "Close"));
    }

    private string UpdateSummary()
    {
        string app = pendingUpdate is { } p ? "AVM v" + p.Version.ToString(3) : appResult;
        string tools = string.Join("\n", toolUpdates.Select(p =>
            $"{p.Tool.Name}   {(p.Current.Length == 0 ? AvmLanguage.Text("Eksik", "Missing") : p.Current)} → {p.Tag}   ({p.Size / 1048576d:0.#} MB)"));
        if (toolFailures.Length > 0)
            tools += "\n" + AvmLanguage.Text("Denetlenemedi: ", "Could not check: ") + toolFailures;
        else if (tools.Length == 0)
            tools = AvmLanguage.Text("Medya araçları güncel.", "Media tools are up to date.");
        return app + "\n\n" + tools;
    }

    private void RefreshUpdateButton()
    {
        int count = toolUpdates.Length + (pendingUpdate == null ? 0 : 1);
        UpdateButton.Content = count > 0
            ? AvmLanguage.Text($"Güncelleme var ({count})", $"Updates available ({count})")
            : AvmLanguage.Text("Güncellemeleri Kontrol Et", "Check for Updates");
        UpdateButton.ToolTip = UpdateSummary();
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEnabled || !UpdateButton.IsEnabled) return;
        if (pendingUpdate == null && toolUpdates.Length == 0)
            await CheckForUpdateAsync(true);
        if (!IsLoaded || (pendingUpdate == null && toolUpdates.Length == 0)) return;
        if (MediaPage.HasActiveDownload || MediaPage.IsAnalyzing || EditorPage.HasActiveExport)
        {
            ShowAvmNotice(Title, AvmLanguage.Text("Önce analiz, indirme veya dışa aktarma işleminin bitmesini bekleyin.",
                "Wait for analysis, downloads or exports to finish."), AvmLanguage.Text("Kapat", "Close"));
            return;
        }

        var panel = new StackPanel { Margin = new Thickness(24) };
        var dialog = new Window
        {
            Owner = this, Width = 490, SizeToContent = SizeToContent.Height, Content = panel,
            Title = AvmLanguage.Text("Güncellemeler", "Updates"), ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new LinearGradientBrush(Color.FromRgb(39, 24, 77), Color.FromRgb(14, 22, 46), 45)
        };
        panel.Children.Add(new TextBlock { Text = UpdateSummary(), Foreground = Brushes.White,
            FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        bool tools = false, app = false;
        void Choice(string text, Action select)
        {
            var button = new Button { Content = text, Style = (Style)FindResource("NavButtonStyle"),
                Background = (Brush)FindResource("ActiveBrush"), Margin = new Thickness(0, 5, 0, 0) };
            button.Click += (_, _) => { select(); dialog.DialogResult = true; };
            panel.Children.Add(button);
        }
        if (toolUpdates.Length > 0)
            Choice(AvmLanguage.Text("Medya araçlarını güncelle", "Update media tools"), () => tools = true);
        if (pendingUpdate != null)
            Choice(AvmLanguage.Text("AVM’yi güncelle", "Update AVM"), () => app = true);
        if (dialog.ShowDialog() != true) return;
        if (tools) await InstallToolsAsync();
        if (app) await InstallAppAsync();
    }

    private async Task InstallToolsAsync()
    {
        using var cancel = new CancellationTokenSource();
        var label = new TextBlock { Foreground = Brushes.White, FontSize = 15 };
        var bar = new ProgressBar { Height = 9, Foreground = Brushes.MediumPurple, Margin = new Thickness(0, 16, 0, 14) };
        var stop = new Button { Content = AvmLanguage.Text("İptal", "Cancel"), Style = (Style)FindResource("NavButtonStyle") };
        stop.Click += (_, _) => { stop.IsEnabled = false; cancel.Cancel(); };
        var panel = new StackPanel { Margin = new Thickness(24), Children = { label, bar, stop } };
        var progress = new Window { Owner = this, Width = 420, SizeToContent = SizeToContent.Height, Content = panel,
            Background = new SolidColorBrush(Color.FromRgb(23, 19, 48)), WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        progress.Closing += (_, args) => args.Cancel = !IsEnabled;
        System.ComponentModel.CancelEventHandler preventClose = (_, args) => args.Cancel = true;
        Closing += preventClose;
        IsEnabled = false;
        var messages = new List<string>();
        try
        {
            progress.Show();
            foreach (var package in toolUpdates)
            {
                if (cancel.IsCancellationRequested) break;
                string name = package.Tool.Name;
                label.Text = name + " · " + package.Tag;
                bar.Maximum = package.Size;
                bar.Value = 0;
                var report = new Progress<long>(n =>
                {
                    bar.Value = n;
                    label.Text = name + (n == package.Size ? AvmLanguage.Text(" · Doğrulanıyor…", " · Verifying…") : $" · {100d * n / package.Size:0}%");
                });
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(10));
                    await Task.Run(() => ToolUpdates.InstallAsync(package, report, timeout.Token));
                    toolUpdates = toolUpdates.Where(p => p != package).ToArray();
                    messages.Add("✓ " + name + " " + package.Tag);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                    messages.Add(name + AvmLanguage.Text(" güncellenemedi. Yeniden deneyin.", " could not be updated. Try again."));
                }
            }
            if (cancel.IsCancellationRequested)
                messages.Add(AvmLanguage.Text("İşlem durduruldu.", "Update stopped."));
        }
        finally
        {
            Closing -= preventClose;
            IsEnabled = true;
            progress.Close();
            RefreshUpdateButton();
        }
        ShowAvmNotice(AvmLanguage.Text("Medya araçları", "Media tools"), string.Join("\n", messages), AvmLanguage.Text("Kapat", "Close"));
    }

    private async Task CheckAppAsync()
    {
        if (pendingUpdate != null) return;
        string? repository = typeof(MainWindow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "AvmUpdateRepository")?.Value;
        if (repository == null || !Regex.IsMatch(repository, @"\A[A-Za-z0-9-]+/[A-Za-z0-9_.-]+\z"))
            return;

        string result = AvmLanguage.Text("Güncelleme denetlenemedi. Daha sonra tekrar deneyin.",
            "Could not check for updates. Please try again later.");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{repository}/releases/latest");
            request.Headers.UserAgent.ParseAdd("Advanced-Video-Manager");
            using var response = await UpdateHttp.SendAsync(request, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                result = AvmLanguage.Text("İndirilebilir bir güncelleme yayını bulunamadı.", "No downloadable update release was found.");
                return;
            }
            if (!response.IsSuccessStatusCode)
                return;
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = release.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            var installed = typeof(MainWindow).Assembly.GetName().Version;
            if (!Regex.IsMatch(tag, @"\A[vV]?\d+\.\d+(?:\.\d+)?\z") ||
                !Version.TryParse(tag.TrimStart('v', 'V'), out var parsed))
                return;
            var version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), 0);
            if (version <= installed)
            {
                result = AvmLanguage.Text("AVM güncel.", "AVM is up to date.");
                return;
            }
            string versionedInstaller = $"AVM-Windows-x64-Setup-v{version.ToString(3)}.exe";
            result = AvmLanguage.Text("Yeni sürümün doğrulanabilir kurulum dosyası bulunamadı.",
                "No verifiable installer was found for the new release.");
            foreach (var file in root.GetProperty("assets").EnumerateArray())
            {
                string? name = file.GetProperty("name").GetString();
                if ((name != versionedInstaller && name != LegacyInstallerName) ||
                    !file.TryGetProperty("digest", out var digest) ||
                    digest.GetString() is not string hash || !Regex.IsMatch(hash, @"\Asha256:[a-fA-F0-9]{64}\z") ||
                    !Uri.TryCreate(file.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var uri) ||
                    uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com" ||
                    !uri.AbsolutePath.Equals($"/{repository}/releases/download/{tag}/{name}", StringComparison.OrdinalIgnoreCase))
                    continue;
                long size = file.GetProperty("size").GetInt64();
                if (size <= 0 || size > 1_000_000_000)
                    continue;
                pendingUpdate = (uri, hash[7..], size, version);
                break;
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            Debug.WriteLine(error.Message);
        }
        finally
        {
            appResult = result;
        }
    }

    private async Task InstallAppAsync()
    {
        if (pendingUpdate is not { } update) return;
        var (uri, hash, size, version) = update;
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")))
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return;
        }
        if (MediaPage.HasActiveDownload || EditorPage.HasActiveExport)
        {
            MessageBox.Show(this, AvmLanguage.Text("Önce devam eden indirme veya dışa aktarmayı bitirin.",
                "Wait for the current download or export to finish."), Title);
            return;
        }
        if (MessageBox.Show(this, AvmLanguage.Text(
                "Güncelleme için AVM yeniden açılacak. Açık düzenlemenizi önce dışa aktarın. Devam edilsin mi?",
                "AVM will restart for the update. Export any open edits first. Continue?"),
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        string folder = Path.Combine(Path.GetTempPath(), "AVM-Update-" + Guid.NewGuid().ToString("N"));
        bool handedOff = false;
        var label = new TextBlock { Text = AvmLanguage.Text("Güncelleme indiriliyor…", "Downloading update…"),
            Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 12) };
        var bar = new ProgressBar { Height = 8, Maximum = size, Foreground = Brushes.MediumPurple };
        var layout = new StackPanel { Margin = new Thickness(22) };
        layout.Children.Add(label);
        layout.Children.Add(bar);
        var progress = new Window { Owner = this, Width = 360, SizeToContent = SizeToContent.Height, Content = layout,
            Background = new SolidColorBrush(Color.FromRgb(23, 19, 48)), WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        progress.Closing += (_, args) => args.Cancel = !handedOff && !IsEnabled;
        System.ComponentModel.CancelEventHandler preventClose = (_, args) => args.Cancel = !handedOff;
        Closing += preventClose;
        IsEnabled = false;
        progress.Show();
        try
        {
            Directory.CreateDirectory(folder);
            string installer = Path.Combine(folder, Path.GetFileName(uri.AbsolutePath));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            using (var response = await UpdateHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using var output = File.Create(installer);
                using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long received = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    received += count;
                    if (received > size) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                    checksum.AppendData(buffer.AsSpan(0, count));
                    bar.Value = received;
                }
                if (received != size || !Convert.ToHexString(checksum.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
            }
            var setup = new ProcessStartInfo(installer) { UseShellExecute = false, WorkingDirectory = folder };
            foreach (string argument in new[] { "/SILENT", "/NORESTART", "/SUPPRESSMSGBOXES", "/SP-",
                         "/LANG=" + AvmLanguage.Current, "/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                         "/AVMUPDATEPID=" + Environment.ProcessId, "/AVMUPDATEVERSION=" + version.ToString(3) })
                setup.ArgumentList.Add(argument);
            using var process = Process.Start(setup) ?? throw new IOException("Installer could not start.");
            handedOff = true;
            progress.Close();
            Application.Current.Shutdown();
        }
        catch (Exception error)
        {
            Debug.WriteLine(error.Message);
            IsEnabled = true;
            progress.Close();
            MessageBox.Show(this, AvmLanguage.Text("Güncelleme indirilemedi veya doğrulanamadı. Daha sonra tekrar deneyin.",
                "The update could not be downloaded or verified. Please try again later."), Title);
        }
        finally
        {
            Closing -= preventClose;
            IsEnabled = true;
            if (!handedOff)
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
