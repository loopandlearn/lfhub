# The hub is published with Native AOT: one native executable, so the runtime image holds
# only the OS libraries it links against, with no .NET runtime.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS base
WORKDIR /app
EXPOSE 8080

# The build stage runs on the builder's own architecture and cross-compiles, so the arm64
# image is compiled natively on an x64 runner, without emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG BUILDARCH
WORKDIR /src

# ILCompiler links the binary with clang and strips it with objcopy. Emitting for another
# architecture also needs a linker and objcopy for it, and its C runtime and zlib to link
# against. archive.ubuntu.com carries amd64 and i386 only, and ports.ubuntu.com the other
# architectures, so each source is pinned to the architectures it holds.
RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends clang zlib1g-dev; \
    if [ "$TARGETARCH" != "$BUILDARCH" ]; then \
        . /etc/os-release; \
        SRC=/etc/apt/sources.list.d/ubuntu.sources; \
        if [ -f "$SRC" ]; then \
            KEY="$(sed -n 's/^Signed-By: *//p' "$SRC" | head -1)"; \
            sed -i "/^Types: deb/a Architectures: $BUILDARCH" "$SRC"; \
        else \
            KEY=""; \
            sed -i "s|^deb http|deb [arch=$BUILDARCH] http|g" /etc/apt/sources.list; \
        fi; \
        : "${KEY:=/usr/share/keyrings/ubuntu-archive-keyring.gpg}"; \
        if [ "$BUILDARCH" = "amd64" ]; then \
            MIRROR=http://ports.ubuntu.com/ubuntu-ports/; \
        else \
            MIRROR=http://archive.ubuntu.com/ubuntu/; \
        fi; \
        printf 'Types: deb\nURIs: %s\nSuites: %s %s-updates %s-backports %s-security\nComponents: main restricted universe multiverse\nArchitectures: %s\nSigned-By: %s\n' \
            "$MIRROR" "$VERSION_CODENAME" "$VERSION_CODENAME" "$VERSION_CODENAME" "$VERSION_CODENAME" \
            "$TARGETARCH" "$KEY" > /etc/apt/sources.list.d/target.sources; \
        dpkg --add-architecture "$TARGETARCH"; \
        apt-get update; \
        apt-get install -y --no-install-recommends llvm "zlib1g-dev:$TARGETARCH"; \
        if [ "$TARGETARCH" = "arm64" ]; then \
            apt-get install -y --no-install-recommends binutils-aarch64-linux-gnu gcc-aarch64-linux-gnu; \
        else \
            apt-get install -y --no-install-recommends binutils-x86-64-linux-gnu gcc-x86-64-linux-gnu; \
        fi; \
    fi; \
    rm -rf /var/lib/apt/lists/*

COPY ["lfhub.csproj", "Directory.Build.props", "global.json", "./"]
RUN RID="linux-$(echo "$TARGETARCH" | sed 's/amd64/x64/')" && dotnet restore lfhub.csproj -r "$RID"
COPY . .

# The image tag the hub is published under (latest or dev), reported in /v1/me, and the
# commit it is built from, which the hub logs after its version.
ARG HUB_CHANNEL=
ARG SOURCE_REVISION=
RUN set -eux; \
    RID="linux-$(echo "$TARGETARCH" | sed 's/amd64/x64/')"; \
    EXTRA=""; \
    if [ "$TARGETARCH" != "$BUILDARCH" ]; then \
        if [ "$TARGETARCH" = "arm64" ]; then \
            EXTRA="-p:ObjCopyName=aarch64-linux-gnu-objcopy"; \
        else \
            EXTRA="-p:ObjCopyName=x86_64-linux-gnu-objcopy"; \
        fi; \
    fi; \
    dotnet publish lfhub.csproj -c Release -r "$RID" --no-restore -o /app/publish \
        -p:HubChannel="$HUB_CHANNEL" -p:SourceRevisionId="$SOURCE_REVISION" $EXTRA

FROM base AS final
COPY --from=build /app/publish/lfhub /app/publish/appsettings.json ./
USER $APP_UID
ENTRYPOINT ["./lfhub"]
