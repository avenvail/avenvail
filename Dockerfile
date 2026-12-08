# syntax=docker/dockerfile:1

# The build stages run on the builder's own architecture; their output is architecture-neutral
# until the natives stage drops other platforms' native libraries.

# --- Frontend: static Nuxt SPA ------------------------------------------------
FROM --platform=$BUILDPLATFORM node:26-slim@sha256:0266f6c9d930c7e62881a56f737231ea23fc02b0e96703da0784a09032f71389 AS frontend
RUN npm install -g pnpm@11.24.0
WORKDIR /src/frontend
COPY frontend/package.json frontend/pnpm-lock.yaml frontend/pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile
COPY frontend/ ./
COPY workflow-library/ ../workflow-library/
RUN pnpm generate

# --- Backend: ASP.NET Core ----------------------------------------------------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS backend
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY backend/Avenvail.Api/Avenvail.Api.csproj backend/Avenvail.Api/
COPY backend/Avenvail.Plugins/Avenvail.Plugins.csproj backend/Avenvail.Plugins/
COPY backend/plugins/Avenvail.Plugins.Ai/Avenvail.Plugins.Ai.csproj backend/plugins/Avenvail.Plugins.Ai/
COPY backend/plugins/Avenvail.Plugins.Core/Avenvail.Plugins.Core.csproj backend/plugins/Avenvail.Plugins.Core/
COPY backend/plugins/Avenvail.Plugins.Chat/Avenvail.Plugins.Chat.csproj backend/plugins/Avenvail.Plugins.Chat/
COPY backend/plugins/Avenvail.Plugins.Discord/Avenvail.Plugins.Discord.csproj backend/plugins/Avenvail.Plugins.Discord/
COPY backend/plugins/Avenvail.Plugins.Documents/Avenvail.Plugins.Documents.csproj backend/plugins/Avenvail.Plugins.Documents/
COPY backend/plugins/Avenvail.Plugins.Email/Avenvail.Plugins.Email.csproj backend/plugins/Avenvail.Plugins.Email/
COPY backend/plugins/Avenvail.Plugins.Http/Avenvail.Plugins.Http.csproj backend/plugins/Avenvail.Plugins.Http/
COPY backend/plugins/Avenvail.Plugins.Immich/Avenvail.Plugins.Immich.csproj backend/plugins/Avenvail.Plugins.Immich/
COPY backend/plugins/Avenvail.Plugins.Images/Avenvail.Plugins.Images.csproj backend/plugins/Avenvail.Plugins.Images/
COPY backend/plugins/Avenvail.Plugins.Notifications/Avenvail.Plugins.Notifications.csproj backend/plugins/Avenvail.Plugins.Notifications/
COPY backend/plugins/Avenvail.Plugins.Media/Avenvail.Plugins.Media.csproj backend/plugins/Avenvail.Plugins.Media/
COPY backend/plugins/Avenvail.Plugins.Ocr/Avenvail.Plugins.Ocr.csproj backend/plugins/Avenvail.Plugins.Ocr/
COPY backend/plugins/Avenvail.Plugins.Paperless/Avenvail.Plugins.Paperless.csproj backend/plugins/Avenvail.Plugins.Paperless/
COPY backend/plugins/Avenvail.Plugins.S3/Avenvail.Plugins.S3.csproj backend/plugins/Avenvail.Plugins.S3/
COPY backend/plugins/Avenvail.Plugins.WebDav/Avenvail.Plugins.WebDav.csproj backend/plugins/Avenvail.Plugins.WebDav/
RUN dotnet restore backend/Avenvail.Api/Avenvail.Api.csproj
COPY backend/Avenvail.Api/ backend/Avenvail.Api/
COPY backend/Avenvail.Plugins/ backend/Avenvail.Plugins/
COPY backend/plugins/ backend/plugins/
COPY workflow-library/ workflow-library/
ARG VERSION=0.0.0-dev
RUN dotnet publish backend/Avenvail.Api/Avenvail.Api.csproj -c Release -o /app --no-restore \
    -p:UseAppHost=false -p:InformationalVersion=$VERSION -p:OpenApiGenerateDocuments=false

# --- Native libraries: keep only the target's own (the publish carries every platform's) ---
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS natives
ARG TARGETARCH
COPY --from=backend /app /app
RUN keep="linux-$(echo "$TARGETARCH" | sed 's/amd64/x64/')" \
    && test -d "/app/runtimes/$keep" \
    && find /app/runtimes -mindepth 1 -maxdepth 1 ! -name "$keep" -exec rm -rf {} +

# --- Runtime: non-root, one port, one data mount -------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5
ARG REVISION=""
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.source="https://github.com/avenvail/avenvail" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY LICENSE ./
COPY --from=natives /app ./
COPY --from=frontend /src/frontend/.output/public ./wwwroot
RUN mkdir -p /data /backups && chown "$APP_UID" /data /backups
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Avenvail__DataDirectory=/data \
    Avenvail__SourceRevision=$REVISION \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
VOLUME /data
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 CMD ["dotnet", "Avenvail.Api.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Avenvail.Api.dll"]
