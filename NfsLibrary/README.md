# NfsLibrary

A pure C#/.NET 10 implementation of **ONC/RPC** (RFC 5531), **NFS v2** (RFC 1094),
and **NFS v3** (RFC 1813) — client and server — in a single DLL with zero third-party dependencies.

## NuGet Install

```
dotnet add package NfsLibrary
```

## NFS Version Selection

Select the version at connect time. Both versions share the same high-level API.

| Feature | NFS v2 | NFS v3 |
|---|---|---|
| Max file size | ~4 GB (32-bit offsets) | 18 EB (64-bit offsets) |
| Directory listing | READDIR (names only) | READDIRPLUS (attrs+handles) |
| Write durability | Always synchronous | Configurable stability |
| Cache consistency | None | WCC (Weak Cache Consistency) |
| ACCESS procedure | No | Yes |
| COMMIT procedure | No | Yes |

## Quick Start: Client

```csharp
// NFS v3 (recommended)
await using var client = await NfsClient.ConnectAsync("192.168.1.10", "/exports/data");

// NFS v2 (legacy server)
await using var client = await NfsClient.ConnectAsync("192.168.1.5", "/data", NfsVersion.V2);

// Same API for both versions:
var entries = await client.ListDirectoryAsync("/");
var bytes   = await client.ReadFileAsync("/reports/q4.pdf");
await client.WriteFileAsync("/uploads/hello.txt", data);
await client.MoveAsync("/inbox/draft.txt", "/sent/draft.txt");
await client.DeleteFileAsync("/temp/scratch.tmp");
var disk = await client.GetDiskInfoAsync();
```

## Quick Start: Server

```csharp
// v3 only
var provider = new LocalFileSystemProvider();
provider.AddExport("/exports/data", "/var/nfs/data");
var server = new NfsServer(provider);
await server.StartAsync();

// v2 + v3 simultaneously (LocalFileSystemProvider implements both interfaces)
var server = new NfsServer(v3Provider: provider, v2Provider: provider);
await server.StartAsync();
```

## Building the NuGet Package

```bash
dotnet build NfsLibrary.csproj -c Release
dotnet pack  NfsLibrary.csproj -c Release
# Output: ./nupkg/NfsLibrary.1.0.0.nupkg  +  NfsLibrary.1.0.0.snupkg (symbols)

dotnet nuget push ./nupkg/NfsLibrary.1.0.0.nupkg \
    --api-key $NUGET_API_KEY \
    --source https://api.nuget.org/v3/index.json
```

## Streaming Large Files

For GB-scale files, always use streams — not `ReadFileAsync`/`WriteFileAsync` which buffer entirely in memory.

```csharp
// Stream a remote NFS file to local disk (zero intermediate allocation)
await using var src = await client.OpenReadAsync("/data/huge.bin", readAheadSize: 4 * 1024 * 1024);
await using var dst = File.Create("/local/huge.bin");
await src.CopyToAsync(dst);

// Stream a local file to NFS (maximum throughput with unstable writes + commit)
await using var nfsWrite = await client.OpenWriteAsync("/data/huge.bin",
    stability: WriteStability.Unstable, bufferSize: 4 * 1024 * 1024);
await File.OpenRead("/local/huge.bin").CopyToAsync(nfsWrite);
await nfsWrite.CommitAsync();   // single COMMIT flushes all unstable writes at once

// Convenience: upload / download helpers that do this for you
await client.UploadFileAsync("/local/huge.bin",   "/nfs/huge.bin",   WriteStability.Unstable);
await client.DownloadFileAsync("/nfs/huge.bin",   "/local/copy.bin");

// Seekable reads — no re-read needed; seeking changes offset only
await using var rs = await client.OpenReadAsync("/data/db.bin");
rs.Position = 1024 * 1024 * 512;     // seek to 512 MB — zero RPCs
var header = new byte[64];
await rs.ReadExactlyAsync(header);    // reads from that offset

// Random-access read+write (v3 only) — for in-place editing
await using var ras = await client.OpenRandomAccessAsync("/data/db.bin");
ras.Seek(4096, SeekOrigin.Begin);
await ras.ReadAsync(buf);             // read page
Modify(buf);
ras.Seek(4096, SeekOrigin.Begin);
await ras.WriteAsync(buf);            // write back in place
await ras.CommitAsync();

// Append to an existing log file
await using var log = await client.OpenAppendAsync("/logs/app.log");
await log.WriteAsync(Encoding.UTF8.GetBytes("Entry at " + DateTime.UtcNow + "\n"));
```

### Choosing a Buffer Size

| Scenario | Recommended buffer |
|---|---|
| Large sequential upload/download over LAN | 4–16 MB |
| Random read access (database, index scan) | 64–256 KB |
| Many small files | 64–256 KB |
| High-latency WAN link | 256 KB–1 MB |
| NFS v2 (8-bit offset, legacy server) | 8–32 KB |

