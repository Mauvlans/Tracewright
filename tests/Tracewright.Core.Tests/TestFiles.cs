namespace Tracewright.Core.Tests;

internal static class TestFiles
{
    public static string Content(params string[] parts) => Path.Combine([AppContext.BaseDirectory, "content", .. parts]);
    public static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name, "evidence.json");
}

internal sealed class TempYaml : IDisposable
{
    public string DirectoryPath { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tracewright-tests-" + Guid.NewGuid().ToString("N"));
    public string Path { get; }

    public TempYaml(string yaml)
    {
        System.IO.Directory.CreateDirectory(DirectoryPath);
        Path = System.IO.Path.Combine(DirectoryPath, "test.yaml");
        File.WriteAllText(Path, yaml);
    }

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}
