# syntax=docker/dockerfile:1

# The build stages run on the builder's own architecture; their output is architecture-neutral
# until the natives stage drops other platforms' native libraries.

# --- Frontend: static Nuxt SPA ------------------------------------------------
FROM --platform=$BUILDPLATFORM node:26-slim@sha256:a74d637856659a6f5bb7e8e815a0c9c0be1901711ae0d0279c1e8a53e8d0c27e AS frontend
RUN npm install -g pnpm@12.29.0
WORKDIR /src/frontend
COPY frontend/package.json frontend/pnpm-lock.yaml frontend/pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile
COPY frontend/ ./
COPY workflow-library/ ../workflow-library/
RUN pnpm generate

# --- Backend: ASP.NET Core ----------------------------------------------------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS backend
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY backend/Avenvail.Api/Avenvail.Api.csproj backend/Avenvail.Api/
COPY backend/Avenvail.Plugins/Avenvail.Plugins.csproj backend/Avenvail.Plugins/
COPY --parents backend/plugins/*/*.csproj ./
RUN dotnet restore backend/Avenvail.Api/Avenvail.Api.csproj
COPY backend/Avenvail.Api/ backend/Avenvail.Api/
COPY backend/Avenvail.Plugins/ backend/Avenvail.Plugins/
COPY backend/plugins/ backend/plugins/
COPY workflow-library/ workflow-library/
ARG VERSION=0.0.0-dev
RUN dotnet publish backend/Avenvail.Api/Avenvail.Api.csproj -c Release -o /app --no-restore \
    -p:UseAppHost=false -p:InformationalVersion=$VERSION -p:OpenApiGenerateDocuments=false

# --- Native libraries: keep only the target's own (the publish carries every platform's) ---
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS natives
ARG TARGETARCH
COPY --from=backend /app /app
RUN keep="linux-$(echo "$TARGETARCH" | sed 's/amd64/x64/')" \
    && test -d "/app/runtimes/$keep" \
    && find /app/runtimes -mindepth 1 -maxdepth 1 ! -name "$keep" -exec rm -rf {} +

# --- Runtime: non-root, one port, one data mount -------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
ARG REVISION=""
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.source="https://github.com/avenvail/avenvail" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY LICENSE ./
COPY --from=natives /app ./
COPY --from=frontend /src/frontend/.output/public ./wwwroot
COPY --chmod=755 deployments/image/entrypoint.sh /usr/local/bin/avenvail-entrypoint
COPY --chmod=755 deployments/image/healthcheck.sh /usr/local/bin/avenvail-healthcheck
RUN test -s /usr/share/zoneinfo/America/Chicago && test -s /usr/share/zoneinfo/Pacific/Kiritimati
RUN mkdir -p /data /backups && chown "$APP_UID" /data /backups
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Avenvail__DataDirectory=/data \
    Avenvail__SourceRevision=$REVISION \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    MALLOC_ARENA_MAX=2
VOLUME /data
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 CMD ["/usr/local/bin/avenvail-healthcheck"]
ENTRYPOINT ["/usr/local/bin/avenvail-entrypoint"]
