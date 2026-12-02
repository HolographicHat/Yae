using System.ComponentModel;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Console;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Ole;
using Proto;
using Spectre.Console;
using YaeAchievement.DataSource;
using YaeAchievement.Network;
using YaeAchievement.Parsers;
using YaeAchievement.Utilities;

namespace YaeAchievement;

internal enum CaptureMethod {
    None,
    Pcap,
    PktMon,
    NativeLibrary,
    NativeLibraryLocal,
}

internal static class Utils {

    public static HttpClient CHttpClient { get; } = new (new SentryHttpMessageHandler(new HttpClientHandler {
        AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip
    })) {
        DefaultRequestHeaders = {
            UserAgent = {
                new ProductInfoHeaderValue("YaeAchievement", GlobalVars.AppVersion.ToString(2))
            }
        }
    };

    public static async Task<byte[]> GetBucketFile(string path, bool useCache = true) {
        var transaction = SentrySdk.StartTransaction(path, "bucket.get");
        SentrySdk.ConfigureScope(static (scope, transaction) => scope.Transaction = transaction, transaction);
        var cacheKey = useCache ? path : null;
        //
        if (_updateInfo?.CdnFiles.TryGetValue(path, out var cdnFile) == true) {
            try {
                var cts = new CancellationTokenSource();
                var data = await cdnFile.Urls
                    .Select(url => GetFileFromCdn(url, cacheKey, cdnFile.Hash, cdnFile.Size, cts.Token))
                    .WhenFirstSuccessful(cts)
                    .Unwrap();
                transaction.Finish();
                return data;
            } catch (Exception e) when (e is SocketException or TaskCanceledException or HttpRequestException or InvalidDataException) {}
        }
        //
        try {
            var cts = new CancellationTokenSource();
            var data = await WhenFirstSuccessful([
                GetFileReal($"https://rin.holohat.work/{path}", cacheKey, cts.Token),
                GetFileReal($"https://ena-rin.holohat.work//{path}", cacheKey, cts.Token),
                GetFileReal($"https://cn-cd-1259389942.file.myqcloud.com/{path}", cacheKey, cts.Token)
            ], cts).Unwrap();
            transaction.Finish();
            return data;
        } catch (Exception e) when (e is SocketException or TaskCanceledException or HttpRequestException) {
            Log.Error(string.Format(App.NetworkError, e.Message));
        }
        transaction.Finish();
        Environment.Exit(-1);
        throw new UnreachableException();
        static async Task<byte[]> GetFileFromCdn(string url, string? cacheKey, uint hash, uint size, CancellationToken cancellationToken) {
            var data = await GetFileReal(url, cacheKey, cancellationToken);
            if (data.Length != size || Crc32.Compute(data) != hash) {
                throw new InvalidDataException();
            }
            if (data.Length > 52 && Unsafe.As<byte, uint>(ref data[0]) == 0x38464947) { // GIF8
                var seed = Unsafe.As<byte, uint>(ref data[44]) ^ 0x01919810;
                var hush = Unsafe.As<byte, uint>(ref data[48]) - 0x32123432; // 　　　　　　　　　？！！
                var span = data.AsSpan()[52..];
                Span<byte> xorTable = stackalloc byte[4096];
                new Random((int) seed).NextBytes(xorTable);
                for (var i = 0; i < span.Length; i++) {
                    span[i] ^= xorTable[i % 4096];
                }
                using var dataStream = new MemoryStream();
                fixed (byte* p = span) {
                    var cmpStream = new UnmanagedMemoryStream(p, span.Length);
                    using var decompressor = new BrotliStream(cmpStream, CompressionMode.Decompress);
                    // ReSharper disable once MethodHasAsyncOverload
                    decompressor.CopyTo(dataStream);
                }
                data = dataStream.ToArray();
                if (Crc32.Compute(data) != hush) {
                    throw new InvalidDataException();
                }
            }
            return data;
        }
        static async Task<byte[]> GetFileReal(string url, string? cacheKey, CancellationToken cancellationToken) {
            using var reqwest = new HttpRequestMessage(HttpMethod.Get, url);
            CacheItem? cache = null;
            if (cacheKey != null && CacheFile.TryRead(cacheKey, out cache)) {
                reqwest.Headers.TryAddWithoutValidation("If-None-Match", $"{cache.Etag}");
            }
            using var response = await CHttpClient.SendAsync(reqwest, cancellationToken);
            if (cache != null && response.StatusCode == HttpStatusCode.NotModified) {
                return cache.Content.ToByteArray();
            }
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var tag = response.Headers.ETag;
            if (cacheKey != null && tag != null) {
                CacheFile.Write(cacheKey, bytes, tag.Tag);
            }
            return bytes;
        }
    }

    public static int ToIntOrDefault(string? value, int defaultValue = 0) {
        return value != null && int.TryParse(value, out var result) ? result : defaultValue;
    }

    public static bool ToBooleanOrDefault(string? value, bool defaultValue = false) {
        return value != null && bool.TryParse(value, out var result) ? result : defaultValue;
    }

    public static unsafe void CopyToClipboard(string text) {
        if (Native.OpenClipboard(Native.GetConsoleWindow())) {
            Native.EmptyClipboard();
            var tLen = text.Length;
            var hGlb = Native.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint) ((tLen + 1) * sizeof(char)));
            if (hGlb.IsNull) {
                var ex = new Win32Exception();
                Native.CloseClipboard();
                throw ex;
            }
            var hPtr = Native.GlobalLock(hGlb);
            if (hPtr == null) {
                var ex = new Win32Exception();
                Native.GlobalFree(hGlb);
                Native.CloseClipboard();
                throw ex;
            }
            var hSpan = new Span<char>(hPtr, tLen + 1);
            text.CopyTo(hSpan);
            hSpan[tLen] = '\0';
            Native.GlobalUnlock(hGlb);
            if (Native.SetClipboardData((uint) CLIPBOARD_FORMAT.CF_UNICODETEXT, (HANDLE) hGlb.Value).IsNull) {
                var ex = new Win32Exception();
                Native.GlobalFree(hGlb);
                Native.CloseClipboard();
                throw ex;
            }
            Native.CloseClipboard();
        } else {
            throw new Win32Exception();
        }
    }

    // ReSharper disable once NotAccessedField.Local
    private static UpdateInfo? _updateInfo;

    public static Task StartSpinnerAsync(string status, Func<StatusContext, Task> func) {
        return AnsiConsole.Status().Spinner(Spinner.Known.SimpleDotsScrolling).StartAsync(status, func);
    }

    public static Task<T> StartSpinnerAsync<T>(string status, Func<StatusContext, Task<T>> func) {
        return AnsiConsole.Status().Spinner(Spinner.Known.SimpleDotsScrolling).StartAsync(status, func);
    }

    public static async Task CheckUpdate(bool downloadLib) {
        try {
            var versionData = await StartSpinnerAsync(App.UpdateChecking, _ => GetBucketFile("schicksal/version"));
            var versionInfo = _updateInfo = UpdateInfo.Parser.ParseFrom(versionData)!;
            if (GlobalVars.AppVersionCode < versionInfo.VersionCode) {
                Log.Info(string.Format(App.UpdateNewVersion, GlobalVars.AppVersionName, versionInfo.VersionName));
                Log.Info(string.Format(App.UpdateDescription, versionInfo.Description));
                if (versionInfo.EnableAutoUpdate) {
                    var newBin = await StartSpinnerAsync(App.UpdateDownloading, _ => GetBucketFile(versionInfo.PackageLink));
                    var tmpPath = Path.GetTempFileName();
                    var updaterPath = Path.Combine(GlobalVars.DataPath, "update.exe");
                    await using (var dstStream = File.Open($"{GlobalVars.DataPath}/update.exe", FileMode.Create)) {
                        await using var srcStream = typeof(Program).Assembly.GetManifestResourceStream("updater")!;
                        await srcStream.CopyToAsync(dstStream);
                    }
                    await File.WriteAllBytesAsync(tmpPath, newBin);
                    if (!ShellOpen(updaterPath, $"{Environment.ProcessId} \"{tmpPath}\"")) {
                        throw new InvalidOperationException("Failed to start updater.");
                    }
                    await StartSpinnerAsync(App.UpdateChecking, _ => Task.Delay(1919810));
                    GlobalVars.PauseOnExit = false;
                    Environment.Exit(0);
                }
                AnsiConsole.MarkupLine($"[link]{App.DownloadLink}[/]", versionInfo.PackageLink);
                if (versionInfo.ForceUpdate) {
                    Environment.Exit(0);
                }
            }
            if (versionInfo.EnableLibDownload && downloadLib) {
                var data = await GetBucketFile("schicksal/lic.dll");
                await File.WriteAllBytesAsync(GlobalVars.LibFilePath, data);
            }
        } catch (IOException e) when ((uint) e.HResult == 0x80070020) { // ERROR_SHARING_VIOLATION
            // The process cannot access the file '{0}' because it is being used by another process.
            Log.Error(e.Message);
            Log.ErrorAndExit("文件被其它程序占用，请 重启电脑 或 解除文件占用 后重试。");
        }
    }

    // ReSharper disable once UnusedMethodReturnValue.Global
    public static bool ShellOpen(string path, string args = "") {
        return new Process {
            StartInfo = new ProcessStartInfo {
                FileName = path,
                UseShellExecute = true,
                Arguments = args
            }
        }.Start();
    }

    internal static Process? GetGameProcess() => Process.GetProcessesByName("YuanShen")
        .Concat(Process.GetProcessesByName("GenshinImpact"))
        .FirstOrDefault(p => File.Exists($"{p.GetFileName()}/../HoYoKProtect.sys"));

    private static GameProcess? _proc;

    public static void InstallExitHook() {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => {
            _proc?.Terminate(0);
            if (GlobalVars.PauseOnExit) {
                Log.Info(App.PressKeyToExit);
                Console.ReadKey();
            }
        };
    }

    public static void InstallExceptionHook() {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => OnUnhandledException((Exception) e.ExceptionObject);
    }

    public static void OnUnhandledException(Exception ex) {
        SentrySdk.CaptureException(ex);
        switch (ex) {
            case ApplicationException ex1:
                Log.Error(ex1.Message);
                break;
            case SocketException ex2:
                Log.Error(string.Format(App.ExceptionNetwork, nameof(SocketException), ex2.Message));
                break;
            case HttpRequestException ex3:
                Log.Error(string.Format(App.ExceptionNetwork, nameof(HttpRequestException), ex3.Message));
                break;
            default:
                Log.Error("", ex);
                break;
        }
        Environment.Exit(-1);
    }

    public static bool IsUnexpectedExit {
        get;
        set {
            field = value;
            if (!value) {
                _proc?.Terminate(0);
#if STORE_DATA && !PUBLISH_AOT
                PlayerPropNotify.OnFinish();
                /*File.WriteAllText("store_data.json", JsonSerializer.Serialize(PlayerStoreNotify.Instance, new JsonSerializerOptions {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                }));*/
#endif
                AchievementAllDataNotify.OnFinish();
                Environment.Exit(0);
            }
        }
    } = true;

    // ReSharper disable once UnusedMethodReturnValue.Global
    public static void StartAndWaitResult(CaptureMethod captureMethod, string exePath) {
        var hash = GetGameHash(exePath);
        var nativeConf = GlobalVars.AchievementInfo.NativeConfig;
        if (!nativeConf.MethodRva.TryGetValue(hash, out var methodRva)) {
            Log.ErrorAndExit($"No match config {exePath} {hash:X8}");
            return;
        }
        foreach (var (seed, isOversea) in nativeConf.DispatchKeySeeds) {
            Packet.AddDispatchKey(seed, isOversea);
        }
        _proc = new GameProcess(exePath);
        Task.Run(() => {
            switch (captureMethod) {
                case CaptureMethod.Pcap:
                    Pcap.StartCapture();
                    break;
                case CaptureMethod.PktMon:
                    PktMon.StartCapture();
                    break;
                case CaptureMethod.NativeLibrary or CaptureMethod.NativeLibraryLocal:
                    NativeLibrary.StartCapture(_proc, methodRva);
                    break;
            }
        }).ContinueWith(task => { if (task.IsFaulted) OnUnhandledException(task.Exception!); });
        if (captureMethod >= CaptureMethod.NativeLibrary) {
            _proc.LoadLibrary(GlobalVars.LibFilePath);
        } else {
            _proc.ResumeMainThread();
        }
        _proc.OnExit += () => {
            if (IsUnexpectedExit) {
                _proc = null;
                Log.Warn(App.GameProcessExit);
                Environment.Exit(114514);
            }
        };
        Log.Info(string.Format(App.GameLoading, _proc.Id));
    }

    public static uint GetGameHash(string exePath) {
        try {
            Span<byte> buffer = stackalloc byte[0x10000];
            using var stream = File.OpenRead(exePath);
            _ = stream.ReadAtLeast(buffer, 0x10000, false);
            return Crc32.Compute(buffer);
        } catch (IOException) {
            return 0xFFFFFFFF;
        }
    }

    internal static unsafe void SetQuickEditMode(bool enable) {
        var handle = Native.GetStdHandle(STD_HANDLE.STD_INPUT_HANDLE);
        CONSOLE_MODE mode = default;
        Native.GetConsoleMode(handle, &mode);
        mode = enable ? mode | CONSOLE_MODE.ENABLE_QUICK_EDIT_MODE : mode &~CONSOLE_MODE.ENABLE_QUICK_EDIT_MODE;
        Native.SetConsoleMode(handle, mode);
    }

    internal static unsafe void FixTerminalFont() {
        if (!CultureInfo.CurrentCulture.Name.StartsWith("zh", StringComparison.InvariantCultureIgnoreCase)) {
            return;
        }
        var handle = Native.GetStdHandle(STD_HANDLE.STD_OUTPUT_HANDLE);
        var fontInfo = new CONSOLE_FONT_INFOEX {
            cbSize = (uint) sizeof(CONSOLE_FONT_INFOEX)
        };
        if (!Native.GetCurrentConsoleFontEx(handle, false, &fontInfo)) {
            return;
        }
        if (fontInfo.FaceName.ToString() == "Terminal") { // 点阵字体
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US"); // todo: use better way like auto set console font etc.
        }
    }

    // https://stackoverflow.com/a/76953892
    private static async Task<Task<TResult>> WhenFirstSuccessful<TResult>(this IEnumerable<Task<TResult>> tasks, CancellationTokenSource cts) {
        Task<TResult>? selectedTask = null;
        var continuations = tasks
            .TakeWhile(_ => !cts.IsCancellationRequested)
            .Select(task => {
                return task.ContinueWith(t => {
                    if (t.IsCompletedSuccessfully) {
                        if (Interlocked.CompareExchange(ref selectedTask, t, null) is null) {
                            cts.Cancel();
                        }
                    }
                }, cts.Token, TaskContinuationOptions.DenyChildAttach | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            });
        var whenAll = Task.WhenAll(continuations);
        try {
            await whenAll.ConfigureAwait(false);
        } catch when (whenAll.IsCanceled) { /* ignore */ }
        return selectedTask!;
    }
}
