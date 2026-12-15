namespace Tracewright.Windows;

/// <summary>Absolute paths for in-box tools. Launching by bare name lets CreateProcess find a planted binary in the
/// exe's folder or the current directory first, which matters because tw runs as SYSTEM / elevated.</summary>
internal static class SystemTools
{
    public static string System32 => Environment.SystemDirectory;
    public static string Fltmc => Path.Combine(System32, "fltmc.exe");
    public static string PowerShell => Path.Combine(System32, "WindowsPowerShell", "v1.0", "powershell.exe");
}
