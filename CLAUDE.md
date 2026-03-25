# NfsLibrary — Claude Code Context

## Project Overview

Pure C#/.NET 10 implementation of **ONC/RPC** and **NFS v3** — both client and server roles.
The library supports mounting, reading, writing, and managing files on an NFS v3 server, as well as
hosting an NFS v3 server backed by a local filesystem.

**NFS v2 has been fully removed.** This codebase is v3 only.

---

## Build & Test

### Run the full test suite (preferred)
```bash
docker compose run --rm test
```
Tests run fully offline inside Docker. Results are written to `./test-results/results.trx`.

### Quick compile check
```bash
docker compose run --rm build
```

### Run tests locally (requires .NET 10 SDK)
```bash
dotnet test NfsLibrary.sln --configuration Release --logger "console;verbosity=normal"
```

### Interpreting test results
- `.trx` files are XML — open in Visual Studio or parse with `dotnet-trx` for a summary.
- All 144 tests should be green. Any failures are regressions.

---

## Solution Structure

```
NfsLibrary.sln
├── NfsLibrary/                        # Main library
│   ├── Abstractions/
│   │   └── INfsFileSystemProvider.cs  # Server-side filesystem abstraction
│   ├── Core/
│   │   ├── Rpc/                       # ONC/RPC transport layer
│   │   │   ├── RpcClient.cs
│   │   │   ├── RpcServer.cs
│   │   │   ├── RpcMessage.cs
│   │   │   ├── RpcTransport.cs
│   │   │   ├── PortMapperClient.cs
│   │   │   └── AuthCredentialFactory.cs
│   │   └── Xdr/                       # XDR serialization
│   │       ├── XdrReader.cs
│   │       ├── XdrReaderExtensions.cs
│   │       └── XdrWriter.cs
│   ├── Facades/
│   │   ├── NfsClient.cs               # High-level client API
│   │   ├── NfsServer.cs               # High-level server host
│   │   └── LocalFileSystemProvider.cs # (+ 4 partial files by concern)
│   │       ├── LocalFileSystemProvider.Attributes.cs
│   │       ├── LocalFileSystemProvider.FileData.cs
│   │       ├── LocalFileSystemProvider.DirectoryOps.cs
│   │       └── LocalFileSystemProvider.Helpers.cs
│   ├── Nfs/
│   │   ├── Mount/
│   │   │   └── MountProtocol.cs
│   │   └── V3/
│   │       ├── NfsV3Client.cs         # Wire-level NFS v3 client procedures
│   │       ├── NfsV3Server.cs         # NFS v3 procedure dispatch
│   │       ├── NfsV3Types.cs          # XDR types (NfsFileHandle, Fattr3, etc.)
│   │       ├── NfsV3Procedures.cs     # Procedure number constants
│   │       └── NfsException.cs
│   ├── Streams/
│   │   ├── NfsReadStream.cs
│   │   ├── NfsWriteStream.cs
│   │   └── NfsRandomAccessStream.cs
│   └── UnixFileMode.cs
└── NfsLibrary.Tests/                  # xUnit test suite
    ├── MockProviderTests.cs
    ├── NfsClientIntegrationTests.cs   # Full client↔server round-trip tests
    ├── NfsV3TypesTests.cs
    ├── RpcServerTests.cs
    ├── UnixModeTests.cs
    ├── UnixCredentialTests.cs
    ├── XdrRoundTripTests.cs
    ├── LocalFileSystemProviderSecurityTests.cs
    └── TestHelpers.cs
```

---

## Key Architecture & Design Decisions

### Server-side abstraction
`INfsFileSystemProvider` is the interface between the NFS v3 protocol handler and the backing
storage. `LocalFileSystemProvider` is the production implementation — it maps NFS operations
to real filesystem calls on the host OS. Custom providers can be dropped in for testing or
alternative storage backends.

### LocalFileSystemProvider partial class split
The file is split into five partial class files, grouped by concern:
- `.cs` — constructor, DI, core wiring
- `.Attributes.cs` — `GetAttr`, `SetAttr`, chmod/chown
- `.FileData.cs` — `Read`, `Write`, `Create`, `Remove`
- `.DirectoryOps.cs` — `ReadDir`, `MkDir`, `RmDir`, `Rename`, `Link`, `Symlink`
- `.Helpers.cs` — internal utilities (path resolution, handle encoding, etc.)

### NfsFileHandle equality
`NfsFileHandle` wraps a `byte[]`. Records use reference equality on arrays by default — content
equality is implemented explicitly. This is critical for Moq strict mock compatibility and
dictionary lookups. **Do not remove the custom `Equals`/`GetHashCode` overrides.**

### XDR stream evaluation order
The `eof` flag in `READDIR` responses must be read **after** all entries are yielded, not before.
Lazy LINQ evaluation over an XDR stream will advance the stream position prematurely if the
`eof` bool is captured early. Keep entries materialised before reading `eof`.

### Unix file mode masking
`File.SetUnixFileMode` only accepts the lower 12 permission bits. Full inode mode values
(including file-type bits in the upper nibble) must be masked: `mode & 0x0FFFu`. Passing the
raw inode value throws `ArgumentException`.

### Symlink targets
Use `FileInfo.LinkTarget` (raw target string) — **not** `File.ResolveLinkTarget(...).FullName`
(which resolves to an absolute path). NFS `READLINK` must return the literal link target.

### Exception handling in NfsV3Server
Every procedure handler wraps its body in a generic `catch (Exception ex)` in addition to
`catch (NfsException)`. Non-NFS exceptions that escape to the RPC layer become opaque
`SystemError` rejections. The generic handler logs and converts them to an appropriate NFS status.

### chown / ownership
Unix ownership changes go through `UnixChown` — a static P/Invoke wrapper around the `chown(2)`
syscall. `File.SetUnixFileMode` does not change ownership.

---

## Testing Approach

- **xUnit** with **Moq** (strict mocks).
- Integration tests spin up a real `NfsServer` bound on `127.0.0.1` and connect with a real
  `NfsClient` — no mocks, no external NFS daemon required.
- Test expectations encode the correct post-operation ownership/permission state. If underlying
  behaviour changes (e.g. correct `chown` changes which permission tier applies), update
  expectations accordingly.

---

## Common Pitfalls

| Symptom | Likely cause |
|---|---|
| Moq `StrictMock` unexpected call on `NfsFileHandle` | Missing content equality — check `Equals`/`GetHashCode` |
| `READDIR` returns empty or doubled entries | XDR stream read order issue — `eof` captured before entries |
| `ArgumentException` in `SetAttr` | Passing full inode mode to `SetUnixFileMode` — mask with `& 0x0FFFu` |
| `READLINK` returns absolute path instead of relative | Using `ResolveLinkTarget` — switch to `LinkTarget` |
| Client gets `SystemError` on unusual input | Missing generic `catch (Exception)` in a procedure handler |
| `chown` has no effect | Using `SetUnixFileMode` for ownership — use `UnixChown` P/Invoke |

---

## Dependencies & Runtime

- **Target framework:** .NET 10
- **Test framework:** xUnit 2.x, Moq
- **Docker image:** `mcr.microsoft.com/dotnet/sdk:10.0`
- **No external NuGet feeds** — `NuGet.Config` locks to nuget.org only
