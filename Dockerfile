# ── Stage 1: restore ─────────────────────────────────────────────────────────
# This stage needs outbound internet access exactly once to pull NuGet packages.
# After the image is built, every subsequent run is fully offline.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS restore

WORKDIR /src

# Copy only the project files first.
# Docker caches this layer separately, so 'dotnet restore' is only re-run when
# a .csproj changes — not on every source code edit.
COPY NfsLibrary/NfsLibrary.csproj           NfsLibrary/
COPY NfsLibrary.Tests/NfsLibrary.Tests.csproj NfsLibrary.Tests/
COPY NfsLibrary.sln                          .

RUN dotnet restore --locked-mode 2>/dev/null || dotnet restore


# ── Stage 2: build & test ─────────────────────────────────────────────────────
# Everything from here runs without any network calls.
# The NuGet package cache from Stage 1 is baked into the image layer.
FROM restore AS build

# Copy the full source tree on top of the already-restored stage
COPY . .

# Build in Release (fail fast on warnings-as-errors if you want to add /warnaserror)
RUN dotnet build NfsLibrary.sln \
        --configuration Release \
        --no-restore \
        --nologo


# ── Stage 3: test runner ──────────────────────────────────────────────────────
FROM build AS test

# Tests are self-contained: NfsServer binds on 127.0.0.1, NfsClient connects
# to 127.0.0.1 — no external NFS server, no internet, no mounted volumes needed.
#
# --no-build:   binaries are already compiled in the build stage
# --logger:     emit TRX (MSTest/xUnit XML) results AND human-readable console output
# --results-directory: collect all TRX files in one place for CI artifact upload
ENTRYPOINT ["dotnet", "test", "NfsLibrary.sln", \
            "--configuration", "Release", \
            "--no-build", \
            "--logger", "trx;LogFileName=results.trx", \
            "--logger", "console;verbosity=normal", \
            "--results-directory", "/test-results"]
