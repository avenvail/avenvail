# syntax=docker/dockerfile:1

# The build stages run on the builder's own architecture; their output is architecture-neutral
# until the natives stage drops other platforms' native libraries.

# --- Frontend: static Nuxt SPA ------------------------------------------------
FROM --platform=$BUILDPLATFORM node:26-slim@sha256:d1bc497dd8ceb2b022365a924f667bca16d1cfe64079911ede70f426a8346818 AS frontend
RUN npm install -g pnpm@12.29.0
WORKDIR /src/frontend
COPY frontend/package.json frontend/pnpm-lock.yaml frontend/pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile
COPY frontend/ ./
COPY workflow-library/ ../workflow-library/
RUN pnpm generate

# --- Backend: ASP.NET Core ----------------------------------------------------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS backend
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
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS natives
ARG TARGETARCH
COPY --from=backend /app /app
RUN keep="linux-$(echo "$TARGETARCH" | sed 's/amd64/x64/')" \
    && test -d "/app/runtimes/$keep" \
    && find /app/runtimes -mindepth 1 -maxdepth 1 ! -name "$keep" -exec rm -rf {} +

# --- Runtime: non-root, one port, one data mount -------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4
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
