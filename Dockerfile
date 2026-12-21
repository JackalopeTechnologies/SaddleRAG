# Dockerfile
#
# Base image note: .NET 10 dropped Debian Bookworm — Microsoft no longer
# publishes 10.0-bookworm* tags on MCR. The only Linux variants available
# for .NET 10 are 10.0-noble (Ubuntu 24.04), 10.0-alpine, and
# 10.0-azurelinux3.0. We use noble because it matches the rest of the
# Linux-side tooling (the build-linux CI job runs ubuntu-latest, which is
# also Ubuntu 24.04). The trade-off is that Ubuntu Noble shipped the
# glibc time_t64 transition, which renamed libasound2 -> libasound2t64;
# the package list below reflects that.

# ── Stage 1: build ───────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG VERSION=0.0.0-dev
WORKDIR /src
COPY . .
RUN dotnet publish SaddleRAG.Mcp/SaddleRAG.Mcp.csproj \
        -m:2 \
        -c Release \
        -r linux-x64 \
        --self-contained true \
        -p:UseGpu=false \
        -p:Version="$VERSION" \
        -p:TreatWarningsAsErrors=true \
        -o /app/publish
RUN grep -Fq "\"SaddleRAG.Mcp/${VERSION}\"" /app/publish/SaddleRAG.Mcp.deps.json

# ── Stage 2: runtime ─────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime

# Playwright / Chromium and PowerShell runtime dependencies.
# libasound2t64 (not libasound2) — Ubuntu Noble's time_t64 transition.
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        curl \
        ca-certificates \
        libatk1.0-0 \
        libatk-bridge2.0-0 \
        libcups2 \
        libdrm2 \
        libgbm1 \
        libgtk-3-0 \
        libnspr4 \
        libnss3 \
        libxcomposite1 \
        libxdamage1 \
        libxfixes3 \
        libxkbcommon0 \
        libxrandr2 \
        libasound2t64 \
        xvfb \
        fonts-liberation \
    && rm -rf /var/lib/apt/lists/*

# Use the PowerShell tool already shipped by the .NET SDK for both the
# build-time install and the service's missing-browser recovery path.
COPY --from=build /usr/share/powershell /usr/share/powershell
ENV PATH="/usr/share/powershell:${PATH}"

WORKDIR /app
COPY --from=build /app/publish .

# Install Playwright browsers using the PowerShell script shipped with publish output
RUN pwsh playwright.ps1 install chromium \
    && rm -rf /var/lib/apt/lists/*

EXPOSE 6100

HEALTHCHECK --interval=30s --timeout=10s --start-period=300s --retries=5 \
    CMD curl -sf http://localhost:6100/health || exit 1

ENTRYPOINT ["./SaddleRAG.Mcp"]
