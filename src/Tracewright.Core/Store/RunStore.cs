using System.Text.Json;

namespace Tracewright.Core.Store;

/// <param name="secureRoot">Called with the root before any run folder is created (Windows: lock the DACL, reject
/// reparse points / non-admin owners). Throwing aborts the run.</param>
public sealed class RunStore(string root, Action<string>? secureRoot = null)
{
    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Tracewright", "runs");

    public string Root { get; } = root;

    /// <summary>Creates runs/r-yyyyMMdd-HHmmss[-n]. The folder is claimed atomically with a CreateNew marker, so two
    /// runs starting in the same second (Intune + manual) never share a folder.</summary>
    public string Create(DateTimeOffset now)
    {
        Directory.CreateDirectory(Root);
        secureRoot?.Invoke(Root);
        var baseId = "r-" + now.ToString("yyyyMMdd-HHmmss");
        for (var i = 1; i < 1000; i++)
        {
            var dir = Path.Combine(Root, i == 1 ? baseId : $"{baseId}-{i}");
            Directory.CreateDirectory(dir);
            try
            {
                using (new FileStream(Path.Combine(dir, ".claim"), FileMode.CreateNew, FileAccess.Write)) { }
                return dir;
            }
            catch (IOException) when (File.Exists(Path.Combine(dir, ".claim"))) { /* taken; try next suffix */ }
        }
        throw new IOException($"Could not claim a run folder under {Root}.");
    }

    public void Write(string runDir, string file, object obj) =>
        File.WriteAllText(Path.Combine(runDir, file), JsonSerializer.Serialize(obj, obj.GetType(), TracewrightJson.Options));

    public void Delete(string runDir)
    {
        // Never let cleanup replace the original exception (e.g. a cancellation).
        try { if (Directory.Exists(runDir)) Directory.Delete(runDir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
