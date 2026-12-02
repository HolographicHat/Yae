using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Spectre.Console;

// ReSharper disable MemberCanBePrivate.Global

namespace YaeAchievement.Utilities;

[Flags]
internal enum LogLevel : byte {
    Trace     = 0x00,
    Debug     = 0x01,
    Info      = 0x02,
    Warn      = 0x03,
    Error     = 0x04,
    Fatal     = 0x05,
    Time      = 0x06,
    LevelMask = 0x0F,
    FileOnly  = 0x10,
}

internal static class Log {

    [DoesNotReturn]
    public static void ErrorAndExit(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Fatal, ex);
        Environment.Exit(-1);
    }

    public static void Error(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Error, ex);
    }

    public static void Warn(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Warn, ex);
    }

    public static void Info(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Info, ex);
    }

    [Conditional("DEBUG")]
    public static void Debug(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Debug, ex);
    }

    [Conditional("DEBUG")]
    public static void Trace(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Trace, ex);
    }

    [Conditional("DEBUG")]
    public static void Time(string value, Exception? ex = null) {
        WriteLog(value, LogLevel.Time, ex);
    }

    public static void WriteLog(string message, LogLevel level, Exception? ex = null) {
        #if DEBUG
        var time = DateTimeOffset.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        #else
        var time = DateTimeOffset.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        #endif
        var color = level switch {
            LogLevel.Error or LogLevel.Fatal => "244;67;54",
            LogLevel.Warn  => "255;235;59",
            LogLevel.Info  => "153;255;153",
            LogLevel.Debug => "91;206;250",
            LogLevel.Trace => "246;168;184",
            LogLevel.Time  => "19;161;14",
            _ => throw new ArgumentException($"Invalid log level: {level}")
        };
        AnsiConsole.Write($"[{time}][\e[38;2;{color}m{level,5}\e[0m] ");
        AnsiConsole.WriteLine(message);
        if (ex != null) {
#if PUBLISH_AOT
            AnsiConsole.WriteLine(ex.ToString());
#else
#pragma warning disable IL3050
            AnsiConsole.WriteException(ex, ExceptionFormats.ShortenPaths | ExceptionFormats.ShowLinks);
#pragma warning restore IL3050
#endif
        }
        if (level == LogLevel.Fatal) {
            WriteLog("Error occurred, press enter key to exit", LogLevel.Error);
            Console.ReadLine();
        }
    }
}
