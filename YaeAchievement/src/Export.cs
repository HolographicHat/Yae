using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Spectre.Console;
using YaeAchievement.Outputs;
using YaeAchievement.Parsers;
using YaeAchievement.Utilities;

// ReSharper disable UnusedMember.Local

namespace YaeAchievement;

public static class Export {

    public static int ExportTo { get; set; } = 114514;

    public static void Choose(AchievementAllDataNotify data) {
        var targets = new Dictionary<string, Action<AchievementAllDataNotify>> {
            { App.ExportTargetCocogoat, ToCocogoat },
            { App.ExportTargetHuTao, ToHuTao },
            { App.ExportTargetPaimon, ToPaimon },
            { App.ExportTargetSeelie, ToSeelie },
            { App.ExportTargetCsv, ToCSV },
            { App.ExportTargetXunkong, ToXunkong },
            { App.ExportTargetTeyvatGuide, ToTeyvatGuide },
            { App.ExportTargetUIAFJson, ToUIAFJson },
            // { "", ToRawJson }
        };
        Action<AchievementAllDataNotify> action;
        if (ExportTo == 114514) {
            var prompt = new SelectionPromptCompat<string>().Title(App.ExportChoose).AddChoices(targets.Keys);
            action = targets[prompt.Prompt()];
        } else {
            action = targets.ElementAtOrDefault(ExportTo).Value ?? ToCocogoat;
        }
        action(data);
    }

    private static void ToCocogoat(AchievementAllDataNotify data) {
        var result = UIAFSerializer.Serialize(data);
        using var request = new HttpRequestMessage();
        request.Method = HttpMethod.Post;
        request.RequestUri = new Uri($"https://77.cocogoat.cn/v1/memo?source={App.AllAchievement}");
        request.Content = new StringContent(result, Encoding.UTF8, "application/json");
        using var response = Utils.CHttpClient.Send(request);
        if (response.StatusCode != HttpStatusCode.Created) {
            AnsiConsole.WriteLine(App.ExportToCocogoatFail, response.StatusCode);
            return;
        }
        var responseText = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var responseJson = JsonSerializer.Deserialize(responseText, CocogoatResponseContext.Default.CocogoatResponse)!;
        var cocogoatUrl = $"https://cocogoat.work/achievement?memo={responseJson.Key}";
        Utils.SetQuickEditMode(true);
        AnsiConsole.MarkupLineInterpolated($"[link]{cocogoatUrl}[/]");
        if (Utils.ShellOpen(cocogoatUrl))
        {
            AnsiConsole.WriteLine(App.ExportToCocogoatSuccess);
        }
    }

    private static void ToHuTao(AchievementAllDataNotify data) {
        if (CheckWinUIAppScheme("hutao")) {
            Utils.CopyToClipboard(UIAFSerializer.Serialize(data));
            Utils.ShellOpen("hutao://achievement/import");
            AnsiConsole.WriteLine(App.ExportToSnapGenshinSuccess);
        } else {
            AnsiConsole.WriteLine(App.ExportToSnapGenshinNeedUpdate);
            Utils.ShellOpen("ms-windows-store://pdp/?productid=9PH4NXJ2JN52");
        }
    }

    private static void ToXunkong(AchievementAllDataNotify data) {
        if (CheckWinUIAppScheme("xunkong")) {
            Utils.CopyToClipboard(UIAFSerializer.Serialize(data));
            Utils.ShellOpen("xunkong://import-achievement?caller=YaeAchievement&from=clipboard");
            AnsiConsole.WriteLine(App.ExportToXunkongSuccess);
        } else {
            AnsiConsole.WriteLine(App.ExportToXunkongNeedUpdate);
            Utils.ShellOpen("ms-windows-store://pdp/?productid=9N2SVG0JMT12");
        }
    }

    private static void ToTeyvatGuide(AchievementAllDataNotify data) {
        if (Process.GetProcessesByName("TeyvatGuide").Length != 0) {
            Utils.CopyToClipboard(UIAFSerializer.Serialize(data));
            Utils.ShellOpen("teyvatguide://import_uiaf?app=Yae");
            AnsiConsole.WriteLine(App.ExportToTauriSuccess);
        } else {
            AnsiConsole.WriteLine(App.ExportToTauriFail);
            Utils.ShellOpen("ms-windows-store://pdp/?productid=9NLBNNNBNSJN");
        }
    }

    // ReSharper disable once InconsistentNaming
    private static void ToUIAFJson(AchievementAllDataNotify data) {
        var path = Path.GetFullPath($"uiaf-{DateTime.Now:yyyyMMddHHmmss}.json");
        if (TryWriteToFile(path, UIAFSerializer.Serialize(data))) {
            AnsiConsole.WriteLine(App.ExportToFileSuccess, path);
        }
    }

    private static void ToPaimon(AchievementAllDataNotify data) {
        var path = Path.GetFullPath($"export-{DateTime.Now:yyyyMMddHHmmss}-paimon.json");
        if (TryWriteToFile(path, PaimonSerializer.Serialize(data))) {
            AnsiConsole.WriteLine(App.ExportToFileSuccess, path);
        }
    }

    private static void ToSeelie(AchievementAllDataNotify data) {
        var path = Path.GetFullPath($"export-{DateTime.Now:yyyyMMddHHmmss}-seelie.json");
        if (TryWriteToFile(path, SeelieSerializer.Serialize(data))) {
            AnsiConsole.WriteLine(App.ExportToFileSuccess, path);
        }
    }

    // ReSharper disable once InconsistentNaming
    private static void ToCSV(AchievementAllDataNotify data) {
        var info = GlobalVars.AchievementInfo;
        var outList = new List<List<object>>();
        foreach (var ach in data.AchievementList.OrderBy(a => a.Id)) {
            if (UnusedAchievement.Contains(ach.Id)) continue;
            if (!info.Items.TryGetValue(ach.Id, out var achInfo) || achInfo == null) {
                AnsiConsole.WriteLine($@"Unable to find {ach.Id} in metadata.");
                continue;
            }
            var finishAt = "";
            if (ach.FinishTimestamp != 0) {
                var ts = Convert.ToInt64(ach.FinishTimestamp);
                finishAt = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            var current = ach.Status != AchievementStatus.Unfinished
                ? ach.CurrentProgress == 0 ? ach.TotalProgress : ach.CurrentProgress
                : ach.CurrentProgress;
            outList.Add([
                ach.Id, ach.Status.ToDesc(), achInfo.Group, achInfo.Name,
                achInfo.Description, current, ach.TotalProgress, finishAt
            ]);
        }
        var path = Path.GetFullPath($"achievement-{DateTime.Now:yyyyMMddHHmmss}.csv");
        try {
            using (var sw = new StreamWriter(path)) {
                // todo: i18n
                sw.WriteLine("\uFEFFID,状态,特辑,名称,描述,当前进度,目标进度,完成时间");
                foreach (var item in outList.OrderBy(v => v[2])) {
                    item[2] = info.Group[(uint) item[2]];
                    for (var i = 0; i < item.Count; i++) {
                        var obj = item[i];
                        if (obj is string s && s.ContainsAny(SearchValues.Create(',', '"', '\r', '\n'))) {
                            sw.Write('"');
                            sw.Write(s.Replace("\"", "\"\""));
                            sw.Write('"');
                        } else {
                            sw.Write(obj.ToString());
                        }
                        if (i != item.Count - 1) {
                            sw.Write(',');
                        }
                    }
                    sw.WriteLine();
                }
            }
            AnsiConsole.WriteLine(App.ExportToFileSuccess, path);
            Process.Start("explorer.exe", $"{Path.GetDirectoryName(path)}");
        } catch (UnauthorizedAccessException) {
            AnsiConsole.WriteLine(App.NoWritePermission, path);
        }
    }

    private static void ToRawJson(AchievementAllDataNotify data) {
        var path = Path.GetFullPath($"export-{DateTime.Now:yyyyMMddHHmmss}-raw.json");
        var text = AchievementRawDataSerializer.Serialize(data);
        if (TryWriteToFile(path, text)) {
            AnsiConsole.WriteLine(App.ExportToFileSuccess, path);
        }
    }

    // ReSharper disable once InconsistentNaming
    private static bool CheckWinUIAppScheme(string protocol) {
        return (string?)Registry.ClassesRoot.OpenSubKey(protocol)?.GetValue("") == $"URL:{protocol}";
    }

    private static readonly List<uint> UnusedAchievement = [ 84517 ];

    private static string ToDesc(this AchievementStatus status) {
        return status switch {
            AchievementStatus.Invalid => App.StatusInvalid,
            AchievementStatus.Finished => App.StatusFinished,
            AchievementStatus.Unfinished => App.StatusUnfinished,
            AchievementStatus.RewardTaken => App.StatusRewardTaken,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
        };
    }

    public static int PrintMsgAndReturnErrCode(this Win32Exception ex, string msg) {
        // ReSharper disable once LocalizableElement
        AnsiConsole.WriteLine($"{msg}: {ex.Message}");
        return ex.NativeErrorCode;
    }

    private static bool TryWriteToFile(string path, string contents) {
        try {
            File.WriteAllText(path, contents);
            return true;
        } catch (UnauthorizedAccessException) {
            AnsiConsole.WriteLine(App.NoWritePermission, path);
            return false;
        }
    }
}

public sealed record CocogoatResponse(string Key);

[JsonSerializable(typeof(CocogoatResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CocogoatResponseContext : JsonSerializerContext;