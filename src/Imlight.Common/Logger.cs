/*
 * Imlight
 * Copyright (C) 2025 Revive101
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <http://www.gnu.org/licenses/>.
 *
 * ========================================================================
 * LOGGING
 * ========================================================================
 * 
 * PURPOSE:
 * Provides a comprehensive logging mechanism using Serilog, with configurable 
 * log levels, multiple output destinations, and rich contextual information.
 * 
 * USAGE EXAMPLE:
 * Logger.Information("User logged in", Logger.Args(userId, username));
 * Logger.Error("Database connection failed", Logger.Args(connectionString));
 * 
 * NOTE:
 * - Requires ConfigurationManager to be initialized before use
 * - Supports console, file, and Seq logging
 * - Automatically captures caller information (class, method, line number)
 * 
 * TODO:
 * - 
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 09/26/2026
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;

namespace Imlight.Common;

/// <summary>
/// Provides a static logging utility with multiple log levels and automatic contextual information capture.
/// </summary>
public class Logger {

    private const byte MaxCallerNameLength = 40;

    /// <summary>
    /// A log file of its own for a helper program the server starts (the Bazaar bot), instead of [Logging] LogPath: two
    /// programs cannot write one log file.
    /// </summary>
    public const string LOG_PATH_VARIABLE = "IMLIGHT_LOG_PATH";

    private static readonly string s_path = Environment.GetEnvironmentVariable(LOG_PATH_VARIABLE) is { Length: > 0 } own ? own
        : ConfigurationManager.Settings["Logging.LogPath"].AsString()
        ?? Path.Combine(Directory.GetCurrentDirectory(), "logs", "log.txt");
    private static readonly string s_logFormat = ConfigurationManager.Settings["Logging.LogFormat"].AsString()
        ?? "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}";
    private static readonly string s_logLevel = ConfigurationManager.Settings["Logging.LogLevel"].AsString()
        ?? "INFO";
    // Old daily logs are deleted by themselves: the newest [Logging] KeepLogFiles files stay (default 7). The bot results
    // are kept for good in the Hive mind archive.
    private static readonly int s_keepFiles = int.TryParse(ConfigurationManager.Settings["Logging.KeepLogFiles"].AsString(), out var keep) && keep > 0
        ? keep : 7;
    private static readonly string s_seqUrl = ConfigurationManager.Settings["Logging.SeqSinkUrl"].AsString()
        ?? "http://localhost:5341";

    // The log stays on this computer: no computer name is added, and Seq only gets it when Seq runs on this
    // computer.
    public static ILogger Log { get; } = CreateLog();

    private static ILogger CreateLog() {
        var config = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(new LoggingLevelSwitch { MinimumLevel = GetLogLevel(s_logLevel) })
            .Enrich.FromLogContext()
            .Enrich.WithThreadId()
            .Enrich.WithThreadName()
            .Enrich.WithEnvironmentName()
            .WriteTo.Console(outputTemplate: s_logFormat)
            .WriteTo.File(s_path, rollingInterval: RollingInterval.Day, retainedFileCountLimit: s_keepFiles);
        if (IsThisComputer(s_seqUrl)) {
            config = config.WriteTo.Seq(s_seqUrl);
        }

        return config.CreateLogger();
    }

    private static bool IsThisComputer(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.IsLoopback || (System.Net.IPAddress.TryParse(uri.Host, out var ip) && System.Net.IPAddress.IsLoopback(ip)));

    /// <summary>
    /// Returns an array of objects that can be used to format a log message.
    /// </summary>
    /// <param name="args">The objects to include in the log message.</param>
    /// <returns>An array of objects that can be used to format a log message.</returns>
    public static object[] Args(params object[] args) => args;

    /// <summary>
    /// Logs a verbose message with optional arguments, along with the calling class, method, and line number.
    /// </summary>
    /// <param name="message">The message to log.</param>
    /// <param name="args">Optional arguments to include in the message.</param>
    /// <param name="callingClass">The name of the calling class (automatically populated by the compiler).</param>
    /// <param name="callingMethod">The name of the calling method (automatically populated by the compiler).</param>
    /// <param name="lineNumber">The line number of the calling method (automatically populated by the compiler).</param>
    public static void Verbose(string message,
                               object[]? args = null,
                               [CallerFilePath] string callingClass = "",
                               [CallerMemberName] string callingMethod = "",
                               [CallerLineNumber] int lineNumber = 0) {
        WriteLog(callingClass, callingMethod, lineNumber, LogEventLevel.Verbose, message, args ?? Array.Empty<object>());
    }

    /// <summary>
    /// Logs a debug message with the specified message and optional arguments.
    /// </summary>
    /// <param name="message">The message to log.</param>
    /// <param name="args">Optional arguments to include in the log message.</param>
    /// <param name="callingClass">The name of the class that called this method (automatically populated by the compiler).</param>
    /// <param name="callingMethod">The name of the method that called this method (automatically populated by the compiler).</param>
    /// <param name="lineNumber">The line number in the source code where this method was called (automatically populated by the compiler).</param>
    public static void Debug(string message,
                              object[]? args = null,
                              [CallerFilePath] string callingClass = "",
                              [CallerMemberName] string callingMethod = "",
                              [CallerLineNumber] int lineNumber = 0) {
        WriteLog(callingClass, callingMethod, lineNumber, LogEventLevel.Debug, message, args ?? Array.Empty<object>());
    }

    /// <summary>
    /// Logs an information message with the specified message and optional arguments.
    /// </summary>
    /// <param name="message">The message to log.</param>
    /// <param name="args">Optional arguments to include in the log message.</param>
    /// <param name="callingClass">The name of the class that called the logger method (automatically populated by the compiler).</param>
    /// <param name="callingMethod">The name of the method that called the logger method (automatically populated by the compiler).</param>
    /// <param name="lineNumber">The line number in the source code where the logger method was called (automatically populated by the compiler).</param>
    public static void Information(string message,
                                   object[]? args = null,
                                   [CallerFilePath] string callingClass = "",
                                   [CallerMemberName] string callingMethod = "",
                                   [CallerLineNumber] int lineNumber = 0) {
        WriteLog(callingClass, callingMethod, lineNumber, LogEventLevel.Information, message, args ?? Array.Empty<object>());
    }

    /// <summary>
    /// Logs a warning message along with the calling class, method and line number.
    /// </summary>
    /// <param name="message">The warning message to log.</param>
    /// <param name="args">Optional arguments to format the warning message.</param>
    /// <param name="callingClass">The calling class name (automatically populated by the compiler).</param>
    /// <param name="callingMethod">The calling method name (automatically populated by the compiler).</param>
    /// <param name="lineNumber">The line number where the warning was logged (automatically populated by the compiler).</param>
    public static void Warning(string message,
                               object[]? args = null,
                               [CallerFilePath] string callingClass = "",
                               [CallerMemberName] string callingMethod = "",
                               [CallerLineNumber] int lineNumber = 0) {
        WriteLog(callingClass, callingMethod, lineNumber, LogEventLevel.Warning, message, args ?? Array.Empty<object>());
    }

    /// <summary>
    /// Logs an error message along with the calling class, method and line number.
    /// </summary>
    /// <param name="message">The error message to log.</param>
    /// <param name="args">Optional arguments to format the error message.</param>
    /// <param name="callingClass">The name of the calling class (automatically populated by the compiler).</param>
    /// <param name="callingMethod">The name of the calling method (automatically populated by the compiler).</param>
    /// <param name="lineNumber">The line number of the calling method (automatically populated by the compiler).</param>
    public static void Error(string message,
                             object[]? args = null,
                             [CallerFilePath] string callingClass = "",
                             [CallerMemberName] string callingMethod = "",
                             [CallerLineNumber] int lineNumber = 0) {
        WriteLog(callingClass, callingMethod, lineNumber, LogEventLevel.Error, message, args ?? Array.Empty<object>());
    }

    /// <summary>
    /// Logs a message with the Fatal log level.
    /// </summary>
    /// <param name="message">The message to log.</param>
    /// <param name="args">Optional arguments to format the message.</param>
    /// <param name="callingClass">The name of the class that called this method. This parameter is optional and is automatically populated by the compiler.</param>
    /// <param name="callingMethod">The name of the method that called this method. This parameter is optional and is automatically populated by the compiler.</param>
    /// <param name="lineNumber">The line number in the source code file where this method was called. This parameter is optional and is automatically populated by the compiler.</param>
    public static void Fatal(string message,
                             object[]? args = null,
                             [CallerFilePath] string callingClass = "",
                             [CallerMemberName] string callingMethod = "",
                             [CallerLineNumber] int lineNumber = 0) {
        WriteLog(callingClass, callingMethod, lineNumber, LogEventLevel.Fatal, message, args ?? Array.Empty<object>());
    }

    private static void WriteLog(string callingClass,
                                 string callingMethod,
                                 int lineNumber,
                                 LogEventLevel logLevel,
                                 string message,
                                 params object[] values) {
        // Trim the calling class to just the class name.
        callingClass = TrimCallingClass(callingClass);
        var callingSpace = $"{callingClass}.{callingMethod}@L{lineNumber}";

        // If the calling space is too long, trim it.
        callingSpace = GetConsistentSpacedName(callingSpace);

        // Push all properties into the context, including the calling space.
        LogContext.PushProperty("CallingSpace", callingSpace);
        var seen = new HashSet<object?>();
        foreach (var value in values) {
            if (seen.Add(value)) {
                // Check if value is a class. If it is, serialize it as json.
                if (value is not string and not ValueType) {
                    if (value is null) {
                        LogContext.PushProperty( "Unknown", "null", true);
                    }
                    else if (value is IEnumerable<object> enumerable) {
                        LogContext.PushProperty(value.GetType().Name, string.Join(", ", enumerable), true);
                    }
                    else {
                        LogContext.PushProperty(value.GetType().Name, value, true);
                    }
                }
                else {
                    LogContext.PushProperty(value.GetType().Name, value);
                }
            }
        }

        Log.Write(logLevel, message, values);
    }

    private static LogEventLevel GetLogLevel(string logLevelString) {
        // Clean the log level string.
        logLevelString = logLevelString.Trim();
        logLevelString = logLevelString.Replace("\"", string.Empty);
        return logLevelString.ToUpperInvariant() switch {
            "TRACE" => LogEventLevel.Verbose,
            "DEBUG" => LogEventLevel.Debug,
            "INFO" => LogEventLevel.Information,
            "WARNING" => LogEventLevel.Warning,
            "ERROR" => LogEventLevel.Error,
            "FATAL" => LogEventLevel.Fatal,
            _ => throw new Exception($"Invalid log level: {logLevelString}"),
        };
    }

    private static string TrimCallingClass(string filePath) {
        // If the file path doesn't contain a '.cs', then it's not a C# file.
        if (!filePath.Contains(".cs")) {
            return filePath;
        }

        // Scope to the area between the final directory separator character and the '.cs' extension.
        var separatorChar = Path.DirectorySeparatorChar;
        var startIndex = filePath.LastIndexOf(separatorChar) + 1;
        var length = filePath.LastIndexOf(".cs", StringComparison.Ordinal) - startIndex;
        return filePath.Substring(startIndex, length);
    }

    private static string GetConsistentSpacedName(string name) {
        if (!string.IsNullOrEmpty(name)) {
            return name.Length > MaxCallerNameLength
                ? name[..MaxCallerNameLength]
                : name.PadRight(MaxCallerNameLength);
        }

        return "Main".PadRight(MaxCallerNameLength);
    }
    
}
