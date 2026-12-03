using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using EasyAdb.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace EasyAdb.Windows;

public partial class MainWindow : Window
{
    private const string Host = "easy-adb.invalid";
    private const string StartPage = "https://" + Host + "/index.html";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string session = Path.Combine(Path.GetTempPath(), "easy-adb", Guid.NewGuid().ToString("N"));
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(15) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient releaseHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private System.Net.IPAddress? homeAddress;
    private readonly HashSet<string> selectedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ApkDownloader downloader;
    private CancellationTokenSource? installing;
    private bool closing;
    private readonly bool verifyInstallation = Environment.GetCommandLineArgs().Contains("--verify-installation");

    public MainWindow()
    {
        InitializeComponent();
        downloader = new ApkDownloader(http, session);
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        try
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyAdb", "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            await Browser.EnsureCoreWebView2Async(environment);
            var web = Browser.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.SetVirtualHostNameToFolderMapping(Host, Path.Combine(AppContext.BaseDirectory, "wwwroot"), CoreWebView2HostResourceAccessKind.Deny);
            web.NavigationStarting += (_, e) => e.Cancel = e.Uri != StartPage;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.WebMessageReceived += Receive;
            if (verifyInstallation)
            {
                web.NavigationCompleted += (_, e) => Console.WriteLine($"Navigation: {e.IsSuccess} {e.WebErrorStatus}");
                await web.AddScriptToExecuteOnDocumentCreatedAsync("""
                    const host = window.chrome.webview;
                    let hasList = false, hasVersion = false, connectRejected = false;
                    host.addEventListener('message', ({data}) => {
                        if (Array.isArray(data.result) && document.querySelector('#root h1')) hasList = true;
                        if (data.id === 'smoke-version') hasVersion = typeof data.result === 'string' && /^\d+\.\d+\.\d+/.test(data.result);
                        if (data.id === 'smoke-connect') connectRejected = typeof data.error === 'string' && data.error.includes('127.0.0.1');
                        if (hasList && hasVersion && connectRejected) host.postMessage({action:'windowReady'});
                    });
                    host.postMessage({id:'smoke-version', action:'version'});
                    host.postMessage({id:'smoke-connect', action:'connect', payload:{endpoint:'127.0.0.1:1'}});
                    """);
            }
            web.Navigate(StartPage);
        }
        catch (Exception ex) when (!closing)
        {
            if (verifyInstallation) { Console.Error.WriteLine(ex); Application.Current.Shutdown(1); return; }
            MessageBox.Show(this, "无法启动界面。请确认已安装 Microsoft Edge WebView2 Runtime。\n" + ex.Message, "Easy ADB");
            Close();
        }
        catch (Exception) when (closing) { }
    }

    private static AdbClient Client()
    {
        var adbPath = ResolveAdbPath(
            Environment.GetEnvironmentVariable("EASY_ADB_PATH"),
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            CommonAndroidSdkRoots(),
            AppContext.BaseDirectory);
        if (adbPath is not null) return new AdbClient(adbPath);
        throw new FileNotFoundException("缺少 ADB 连接组件。请重新运行 Easy ADB 安装程序修复。");
    }

    internal static string? ResolveAdbPath(
        string? easyAdbPath,
        string? pathVariable,
        string? androidHome,
        string? androidSdkRoot,
        IEnumerable<string> commonSdkRoots,
        string appBaseDirectory)
    {
        var direct = ExistingFullPath(easyAdbPath);
        if (direct is not null) return direct;

        foreach (var entry in (pathVariable ?? string.Empty).Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;

            var fromPath = ExistingFullPath(Path.Combine(directory, "adb.exe"));
            if (fromPath is not null) return fromPath;
        }

        foreach (var sdkRoot in new[] { androidHome, androidSdkRoot }.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            var fromEnvironment = ExistingFullPath(Path.Combine(sdkRoot!, "platform-tools", "adb.exe"));
            if (fromEnvironment is not null) return fromEnvironment;
        }

        foreach (var sdkRoot in commonSdkRoots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            var fromAndroidStudio = ExistingFullPath(Path.Combine(sdkRoot, "platform-tools", "adb.exe"));
            if (fromAndroidStudio is not null) return fromAndroidStudio;
        }

        return ExistingFullPath(Path.Combine(appBaseDirectory, "platform-tools", "adb.exe"));
    }

    private static IEnumerable<string> CommonAndroidSdkRoots()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        return new[]
        {
            SdkRoot(localAppData, "Android", "Sdk"),
            SdkRoot(userProfile, "Android", "Sdk"),
            SdkRoot(userProfile, "AppData", "Local", "Android", "Sdk"),
            SdkRoot(commonAppData, "Android", "Sdk"),
            SdkRoot(programFiles, "Android", "Android Studio", "sdk")
        }.OfType<string>();

        static string? SdkRoot(string basePath, params string[] parts) =>
            string.IsNullOrWhiteSpace(basePath) ? null : Path.Combine(new[] { basePath }.Concat(parts).ToArray());
    }

    private static string? ExistingFullPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;

        var value = candidate.Trim().Trim('"');
        try
        {
            var fullPath = Path.GetFullPath(value);
            return File.Exists(fullPath) ? fullPath : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private void Send(object message)
    {
        if (!closing) Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (closing || args.Source != StartPage) return;
        JsonElement id = default;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var request = document.RootElement;
            var action = request.GetProperty("action").GetString();
            if (verifyInstallation && action == "windowReady")
            {
                Console.WriteLine("PASS: React window received installed ADB device list");
                _ = Dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown(0)));
                return;
            }
            if (action == "drop")
            {
                if (installing == null && args.AdditionalObjects is { Count: 1 } items && items[0] is CoreWebView2File file && IsApk(file.Path))
                {
                    selectedFiles.Add(file.Path);
                    Send(new { @event = "file", value = file.Path });
                }
                return;
            }
            id = request.GetProperty("id").Clone();
            request.TryGetProperty("payload", out var payload);
            string Text(string key) => payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            object? result = null;
            NativeTools.ValidatePayload(action!, payload);
            switch (action)
            {
                case "version": result = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion; break;
                case "discoverDevices": result = await Client().DiscoverAsync(homeAddress, lifetime.Token); break;
                case "sendText": await Client().SendTextAsync(Text("serial"), Text("text"), lifetime.Token); break;
                case "checkUpdate": result = new { version = await NativeTools.LatestAsync(releaseHttp, lifetime.Token) }; break;
                case "openReleases":
                    Process.Start(new ProcessStartInfo(NativeTools.Releases) { UseShellExecute = true })?.Dispose();
                    break;
                case "openRepository":
                    Process.Start(new ProcessStartInfo("https://github.com/Panda2Chan/easy-adb") { UseShellExecute = true })?.Dispose();
                    break;
                case "listApps": result = await Client().ListAppsAsync(Text("serial"), lifetime.Token); break;
                case "appFaces": result = await Client().AppFacesAsync(Text("serial"), Text("packages"), lifetime.Token); break;
                case "appInfo": result = await Client().AppInfoAsync(Text("serial"), Text("packageName"), lifetime.Token); break;
                case "uninstallApp": await Client().UninstallAppAsync(Text("serial"), Text("packageName"), lifetime.Token); break;
                case "list": result = await Client().ListAsync(lifetime.Token); break;
                case "connect":
                    await Client().ConnectAsync(Text("endpoint"), lifetime.Token);
                    homeAddress = NativeTools.HomeAddress(Text("endpoint"));
                    break;
                case "pair": await Client().PairAsync(Text("endpoint"), Text("code"), lifetime.Token); break;
                case "pick":
                    var dialog = new OpenFileDialog { Filter = "Android 安装包 (*.apk;*.apks;*.xapk)|*.apk;*.apks;*.xapk", CheckFileExists = true };
                    // 等 WebView2 消息回调返回，再打开原生模态对话框。
                    if (await Dispatcher.InvokeAsync(() => dialog.ShowDialog(this)) == true && IsApk(dialog.FileName))
                    {
                        selectedFiles.Add(dialog.FileName);
                        result = dialog.FileName;
                    }
                    break;
                case "preflightPackage": result = await PreflightAsync(Text("serial"), Text("file"), Text("url")); break;
                case "installPreflight": await InstallPreparedAsync(Text("serial"), Text("token"), Text("allowDowngrade") == "true"); break;
                case "cancel": installing?.Cancel(); break;
                default: throw new InvalidOperationException("未知操作。");
            }
            Send(new { id, result });
        }
        catch (Exception ex)
        {
            if (id.ValueKind != JsonValueKind.Undefined)
                Send(new { id, error = ex is OperationCanceledException ? "操作已中止。可刷新设备后重试。" : ex.Message });
        }
    }

    private static bool IsApk(string file) => new[] { ".apk", ".apks", ".xapk" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && File.Exists(file);

    private async Task<object> PreflightAsync(string serial, string file, string url)
    {
        if (installing != null) throw new InvalidOperationException("已有安装任务正在进行。");
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("请先选择目标设备。");
        if ((file.Length == 0) == (url.Length == 0)) throw new ArgumentException("请选择一个 APK 来源。");
        if (file.Length > 0 && (!selectedFiles.Contains(file) || !IsApk(file))) throw new ArgumentException("请重新选择本地 APK。");
        var client = Client();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        installing = operation;
        try
        {
            if (url.Length > 0)
            {
                Send(new { @event = "stage", value = "downloading" });
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                deadline.CancelAfter(TimeSpan.FromMinutes(15));
                try
                {
                    file = await downloader.DownloadAsync(url, new Progress<int>(p => Send(new { @event = "progress", value = p })), deadline.Token,
                        new Progress<DownloadBytes>(bytes => Send(new { @event = "downloadBytes", value = bytes })));
                }
                catch (OperationCanceledException) when (!operation.IsCancellationRequested)
                {
                    throw new TimeoutException("下载超时，请检查网络后重试。");
                }
            }
            return await PrepareFilesAsync(client, serial, file, operation.Token);
        }
        finally
        {
            installing = null;
            if (closing) _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        closing = true;
        lifetime.Cancel();
        if (installing != null) { args.Cancel = true; return; }
        releaseHttp.Dispose();
        http.Dispose();
        Browser.Dispose();
        try { if (Directory.Exists(session)) Directory.Delete(session, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
