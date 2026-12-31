using System;

namespace TbmDefense;

/// <summary>Controls how much detail TbmDefense sends to its own BepInEx log source.</summary>
internal enum DefenseVerbosity { Errors, Warnings, Info, Debug, Trace }

/// <summary>Provides level-specific sinks. Conditional invocation avoids formatting disabled messages.</summary>
internal static class DefenseLog
{
    internal static Action<string> Error { get; private set; }
    internal static Action<string> Warning { get; private set; }
    internal static Action<string> Info { get; private set; }
    internal static Action<string> Debug { get; private set; }
    internal static Action<string> Trace { get; private set; }

    /// <summary>Applies a new threshold immediately without changing other plugins' log settings.</summary>
    internal static void Configure(DefenseVerbosity level, Action<string> error, Action<string> warning, Action<string> info)
    {
        Error = error;
        Warning = level >= DefenseVerbosity.Warnings ? warning : null;
        void Detail(string tag, string message) => info($"[{DateTime.UtcNow:HH:mm:ss.fff}Z] [{tag}] {message}");
        Info = level >= DefenseVerbosity.Info ? message => Detail("Info", message) : null;
        // BepInEx normally excludes Debug from LogOutput.log. Keep detailed events on our Info channel.
        Debug = level >= DefenseVerbosity.Debug ? message => Detail("Debug", message) : null;
        Trace = level >= DefenseVerbosity.Trace ? message => Detail("Trace", message) : null;
    }

    private static readonly System.Collections.Generic.HashSet<string> warned = new();

    internal static void WarnOnce(Exception error, [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        if (Warning != null && warned.Add(operation)) Warning($"{operation} failed: {error}");
    }

    /// <summary>Releases references to the plugin logger on unload.</summary>
    internal static void Reset()
    {
        warned.Clear();
        Error = Warning = Info = Debug = Trace = null;
    }
}
