namespace NfsLibrary.Tests;

/// <summary>Creates a temp directory that is deleted on Dispose.</summary>
internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName());

    public TempDirectory() => Directory.CreateDirectory(Path);
    public void Dispose()  => Directory.Delete(Path, recursive: true);
}

/// <summary>Creates a temp file that is deleted on Dispose.</summary>
internal sealed class TempFile : IDisposable
{
    public string Path { get; } = System.IO.Path.GetTempFileName();
    public void Dispose() => File.Delete(Path);
}

/// <summary>Thread-safe port allocator so parallel tests don't collide.</summary>
internal static class PortHelper
{
    private static int _base = 14000;
    public static int NextPort() => Interlocked.Add(ref _base, 2);
}
