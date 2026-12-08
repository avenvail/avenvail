# syntax=docker/dockerfile:1
# Build from the repository root: docker build -f workers/media/Dockerfile .

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY workers/shared/Avenvail.Workers.Shared/Avenvail.Workers.Shared.csproj workers/shared/Avenvail.Workers.Shared/
COPY workers/media/Avenvail.Media.Worker/Avenvail.Media.Worker.csproj workers/media/Avenvail.Media.Worker/
RUN if [ "$TARGETARCH" = arm64 ]; then echo linux-arm64; else echo linux-x64; fi > /rid \
    && dotnet restore workers/media/Avenvail.Media.Worker/Avenvail.Media.Worker.csproj -r "$(cat /rid)"
COPY workers/shared/Avenvail.Workers.Shared/ workers/shared/Avenvail.Workers.Shared/
COPY workers/media/Avenvail.Media.Worker/ workers/media/Avenvail.Media.Worker/
ARG VERSION=0.0.0-dev
RUN dotnet publish workers/media/Avenvail.Media.Worker/Avenvail.Media.Worker.csproj -c Release -o /app --no-restore \
    -r "$(cat /rid)" --self-contained false -p:UseAppHost=false -p:InformationalVersion=$VERSION

# Runs the worker's tests against the same ffmpeg package the image ships: docker build --target test -f workers/media/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS test
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY workers/shared/ workers/shared/
COPY workers/media/ workers/media/
RUN dotnet test workers/media/Avenvail.Media.Worker.Tests -c Release

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5
# The distribution's ffmpeg (the .NET 10 images are Ubuntu 24.04): fixes arrive with normal image rebuilds, for amd64 and arm64 alike.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir /scratch && chown "$APP_UID" /scratch
ARG REVISION=""
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.source="https://github.com/avenvail/avenvail" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY LICENSE ./
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080 \
    MEDIA_SCRATCH_DIRECTORY=/scratch \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
VOLUME /scratch
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=20s --retries=3 CMD ["dotnet", "Avenvail.Media.Worker.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Avenvail.Media.Worker.dll"]
