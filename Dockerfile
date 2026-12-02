# syntax=docker/dockerfile:1

# The build stages run on the builder's own architecture; their output is architecture-neutral.

# --- Frontend: static Nuxt SPA ------------------------------------------------
FROM --platform=$BUILDPLATFORM node:26-slim AS frontend
RUN npm install -g pnpm@11.24.0
WORKDIR /src/frontend
COPY frontend/package.json frontend/pnpm-lock.yaml frontend/pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile
COPY frontend/ ./
RUN pnpm generate

# --- Backend: ASP.NET Core ----------------------------------------------------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY backend/Tessra.Api/Tessra.Api.csproj backend/Tessra.Api/
COPY backend/Tessra.Plugins/Tessra.Plugins.csproj backend/Tessra.Plugins/
COPY backend/plugins/Tessra.Plugins.Ai/Tessra.Plugins.Ai.csproj backend/plugins/Tessra.Plugins.Ai/
COPY backend/plugins/Tessra.Plugins.Core/Tessra.Plugins.Core.csproj backend/plugins/Tessra.Plugins.Core/
COPY backend/plugins/Tessra.Plugins.Discord/Tessra.Plugins.Discord.csproj backend/plugins/Tessra.Plugins.Discord/
COPY backend/plugins/Tessra.Plugins.Http/Tessra.Plugins.Http.csproj backend/plugins/Tessra.Plugins.Http/
COPY backend/plugins/Tessra.Plugins.Images/Tessra.Plugins.Images.csproj backend/plugins/Tessra.Plugins.Images/
COPY backend/plugins/Tessra.Plugins.Ocr/Tessra.Plugins.Ocr.csproj backend/plugins/Tessra.Plugins.Ocr/
RUN dotnet restore backend/Tessra.Api/Tessra.Api.csproj
COPY backend/Tessra.Api/ backend/Tessra.Api/
COPY backend/Tessra.Plugins/ backend/Tessra.Plugins/
COPY backend/plugins/ backend/plugins/
ARG VERSION=0.0.0-dev
RUN dotnet publish backend/Tessra.Api/Tessra.Api.csproj -c Release -o /app --no-restore \
    -p:UseAppHost=false -p:InformationalVersion=$VERSION

# --- Runtime: non-root, one port, one data mount -------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=backend /app ./
COPY --from=frontend /src/frontend/.output/public ./wwwroot
RUN mkdir -p /data /backups && chown "$APP_UID" /data /backups
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Tessra__DataDirectory=/data \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
VOLUME /data
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 CMD ["dotnet", "Tessra.Api.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Tessra.Api.dll"]
