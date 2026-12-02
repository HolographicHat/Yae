using System.CommandLine;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Spectre.Console;
using YaeAchievement.Parsers;
using YaeAchievement.Utilities;
using static YaeAchievement.Utils;

namespace YaeAchievement;

internal static class Program {

    public static async Task<int> Main(string[] args) {

        AnsiConsole.WriteLine(@"----------------------------------------------------");
        AnsiConsole.WriteLine(App.AppBanner, GlobalVars.AppVersionName);
        AnsiConsole.WriteLine(@"https://github.com/HolographicHat/YaeAchievement");
        AnsiConsole.WriteLine(@"----------------------------------------------------");

        var gameFileOption = new Option<FileInfo>("--game") {
            Description = "The path to the game executable file.",
        };
        var exportTargetOption = new Option<int>("--target") {
            Description = "The target platform for exporting data.",
            DefaultValueFactory = _ => 114514,
        };
        var captureMethodOption = new Option<CaptureMethod>("--capture") {
            Description = "The method to capture data.",
        };
        var rootCommand = new RootCommand {
            Options = {
                gameFileOption,
                exportTargetOption,
                captureMethodOption,
            },
        };
        rootCommand.SetAction(async parseResult => {
            if (parseResult.Errors.Count != 0) {
                foreach (var error in parseResult.Errors) {
                    await Console.Error.WriteLineAsync(error.Message);
                }
                return;
            }
            var gamePath = parseResult.GetValue(gameFileOption)?.FullName;
            var exportTarget = parseResult.GetValue(exportTargetOption);
            var captureMethod = parseResult.GetValue(captureMethodOption);
            if (captureMethod == CaptureMethod.None) {
                if (NativeLibrary.TryLoad("wpcap.dll", out _)) {
                    captureMethod = CaptureMethod.Pcap;
                } else if (NativeLibrary.TryLoad("PktMonApi.dll", out _)) {
                    captureMethod = CaptureMethod.PktMon;
                } else {
                    captureMethod = CaptureMethod.NativeLibrary;
                }
            }
            await YaeMain(gamePath ?? "auto", exportTarget, captureMethod);
        });
        return await rootCommand.Parse(args).InvokeAsync();
    }

    private static async Task YaeMain(string gamePath, int exportTarget, CaptureMethod captureMethod) {
        if (!new Mutex(true, @"Global\YaeMiku~uwu").WaitOne(0, false)) {
            Log.Error(App.AnotherInstance);
            Environment.Exit(302);
        }
        SentrySdk.Init(options => {
            options.Dsn = File.Exists($"{GlobalVars.DataPath}/DISABLE_TELEMETRY")
                ? ""
                : "https://92f11b64b0ef52cabc94f21df0428f5b@sentry.snapgenshin.cn/9";
#if DEBUG && false
            options.Debug = true;
#endif
            options.TracesSampleRate = 1.0;
            options.AutoSessionTracking = true;
            options.Release = GlobalVars.AppVersionName;
            options.CacheDirectoryPath = GlobalVars.DataPath;
        });
        InstallExitHook();
        InstallExceptionHook();

        if (GetGameProcess() != null) {
            Log.ErrorAndExit(string.Format(App.GenshinIsRunning, 0));
        }
        SentrySdk.Logger.LogInfo(log => {
            log.SetAttribute("args.game", "X");
            log.SetAttribute("args.target", exportTarget);
            log.SetAttribute("args.capture", captureMethod);
        }, "Initialized.");

        await CheckUpdate(captureMethod == CaptureMethod.NativeLibrary);

        AppConfig.Load(gamePath);
        Export.ExportTo = exportTarget;

        AchievementAllDataNotify? data = null;
        try {
            if (CacheFile.TryRead("achievement_data", out var cache)) {
                _ = AchievementAllDataNotify.TryParseFrom(cache.Content.ToByteArray(), out data);
            }
        } catch (Exception) { /* ignored */ }

        if (data != null && CacheFile.GetLastWriteTime("achievement_data").AddMinutes(60) > DateTime.UtcNow) {
            var prompt = new SelectionPromptCompat<string>()
                .Title(App.UsePreviousData)
                .AddChoices(App.CommonYes, App.CommonNo);
            if (prompt.Prompt() == App.CommonYes) {
                Export.Choose(data);
                return;
            }
        }
        GlobalVars.AchievementInfo.NativeConfig.DispatchKeySeeds[0x45D023F15E78EFD0] = false;
        StartAndWaitResult(captureMethod, AppConfig.GamePath);
        SpinWait.SpinUntil(() => false);
    }

    [ModuleInitializer]
    internal static void SetupConsole() {
        SetQuickEditMode(false);
        Console.InputEncoding = Console.OutputEncoding = Encoding.UTF8;
        FixTerminalFont();
    }

}
