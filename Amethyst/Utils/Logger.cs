using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;

namespace Amethyst.Utils;

/// <summary>
///     A logging class which mimics GLOG's trace style. While not highly configurable, this is
///     designed to be a simple drag and drop logger which relies solely on built-in C# APIs
/// </summary>
/// @https://github.com/KinectToVR/Amethyst-Installer @Hekky
public static partial class Logger
{
    public static string LogFilePath { get; set; }
    public static EventHandler<string> OnLogMessage { get; set; }
    public static string Tag { get; set; } = "";

    #region Log Functions

    public static void Info(string text, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(text, "I", lineNumber, filePath, memberName));
        OnLogMessage?.Invoke(null, text);
    }

    public static void Info(object obj, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(obj.ToString(), "I", lineNumber, filePath, memberName));
        OnLogMessage?.Invoke(null, obj.ToString());
    }

    public static void Warn(string text, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(text, "W", lineNumber, filePath, memberName), ConsoleColor.Yellow);
        OnLogMessage?.Invoke(null, text);
    }

    public static void Warn(object obj, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(obj.ToString(), "W", lineNumber, filePath, memberName), ConsoleColor.Yellow);
        OnLogMessage?.Invoke(null, obj.ToString());
    }

    public static void Error(string text, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(text, "E", lineNumber, filePath, memberName), ConsoleColor.Red);
        OnLogMessage?.Invoke(null, text);
    }

    public static void Error(Exception exception, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(
            $"Exception occurred! {exception.GetType().Name} " +
            $"in {exception.Source}: {exception.Message}\n{exception.StackTrace}",
            "E", lineNumber, filePath, memberName), ConsoleColor.Red);
        OnLogMessage?.Invoke(null, exception.ToString());
    }

    public static void Error(object obj, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(obj.ToString(), "E", lineNumber, filePath, memberName), ConsoleColor.Red);
        OnLogMessage?.Invoke(null, obj.ToString());
    }

    public static void Fatal(string text, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(text, "F", lineNumber, filePath, memberName), ConsoleColor.DarkRed);
        OnLogMessage?.Invoke(null, text);
    }

    public static void Fatal(Exception exception, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(
            $"Exception occurred! {exception.GetType().Name} " +
            $"in {exception.Source}: {exception.Message}\n{exception.StackTrace}",
            "F", lineNumber, filePath, memberName), ConsoleColor.DarkRed);
        OnLogMessage?.Invoke(null, exception.ToString());
    }

    public static void Fatal(object obj, [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternal(FormatToLogMessage(obj.ToString(), "F", lineNumber, filePath, memberName), ConsoleColor.DarkRed);
        OnLogMessage?.Invoke(null, obj.ToString());
    }

    internal static void PrivateDoNotUseLogExecption(string message, string displayString,
        [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        LogInternalUniqueMessage(FormatToLogMessage(message, "F", lineNumber, filePath, memberName),
            FormatToLogMessage(displayString, "F", lineNumber, filePath, memberName), ConsoleColor.DarkRed);
    }

    #endregion

    #region Logger Internals

    /// <summary>
    ///     Initializes the logger
    /// </summary>
    public static void Init(string filePath = "")
    {
        if (Design.IsDesignMode) return;

        LogFilePath = string.IsNullOrEmpty(filePath) ?
            $"{Assembly.GetCallingAssembly().GetName().Name}" +
            $"_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log" :
            filePath;

        LogFilePath = Path.GetFullPath(LogFilePath);
        var dir = Path.GetFullPath(Path.GetDirectoryName(LogFilePath) ?? string.Empty);

        var loggingPathDidntExist = false;
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            loggingPathDidntExist = true;
        }

        // Create the file, rest of the methods will append
        File.Create(LogFilePath).Close();

        if (loggingPathDidntExist)
            LogInternal($"Created logging directory at \"{dir}\"");

        LogInternal($"Log file created at: {DateTime.Now:yyyy/MM/dd HH:mm:ss}");
        LogInternal($"Running on machine: {Environment.MachineName}");
        LogInternal("Running duration (h:mm:ss): 0:00:00");
        LogInternal("Log line format: [IWEF]yyyyMMdd HH:mm:ss.ffffff threadid file::member:line] msg");
    }

    private static string FormatToLogMessage(string message, string level, int lineNumber, string filePath,
        string memberName)
    {
        return $"{level}{DateTime.Now:yyyyMMdd HH:mm:ss.ffffff} " +
               $"{Environment.CurrentManagedThreadId,5:#####} {Path.GetFileName(filePath)}::{memberName}:{lineNumber}] {message}";
    }

    private static void LogInternal(string message)
    {
        Console.ResetColor();
        Console.WriteLine(message);

        if (Design.IsDesignMode) return;

        if (LogFilePath is null)
            throw new InvalidOperationException("Tried logging something without calling Logger.Init()! Aborting...");

        try
        {
            File.AppendAllLines(LogFilePath, [message]);
        }
        catch (Exception)
        {
            // ignored
        }

#if DEBUG
        Debug.WriteLine((string.IsNullOrEmpty(Tag) ? "" : $"[{Tag}] ") + message);
#endif
    }

    private static void LogInternal(string message, ConsoleColor color)
    {
        Console.ForegroundColor = color;
        Console.WriteLine(message);

        if (Design.IsDesignMode) return;

        if (LogFilePath is null)
            throw new InvalidOperationException("Tried logging something without calling Logger.Init()! Aborting...");

        try
        {
            File.AppendAllLines(LogFilePath, [message]);
        }
        catch (Exception)
        {
            // ignored
        }

#if DEBUG
        Debug.WriteLine((string.IsNullOrEmpty(Tag) ? "" : $"[{Tag}] ") + message);
#endif
    }

    private static void LogInternalUniqueMessage(string message, string messageUi, ConsoleColor color)
    {
        Console.ForegroundColor = color;
        Console.WriteLine(message);

        if (Design.IsDesignMode) return;

        if (LogFilePath is null)
            throw new InvalidOperationException("Tried logging something without calling Logger.Init()! Aborting...");

        try
        {
            File.AppendAllLines(LogFilePath, [message]);
        }
        catch (Exception)
        {
            // ignored
        }

#if DEBUG
        Debug.WriteLine((string.IsNullOrEmpty(Tag) ? "" : $"[{Tag}] ") + message);
#endif
    }

    #endregion
}
