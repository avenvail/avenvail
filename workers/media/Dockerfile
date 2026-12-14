# syntax=docker/dockerfile:1
# Build from the repository root: docker build -f workers/media/Dockerfile .

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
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
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS test
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY workers/shared/ workers/shared/
COPY workers/media/ workers/media/
RUN dotnet test workers/media/Avenvail.Media.Worker.Tests -c Release

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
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
COPY --chmod=755 deployments/image/healthcheck.sh /usr/local/bin/avenvail-healthcheck
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080 \
    MEDIA_SCRATCH_DIRECTORY=/scratch \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
VOLUME /scratch
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=20s --retries=3 CMD ["/usr/local/bin/avenvail-healthcheck", "/health"]
ENTRYPOINT ["dotnet", "Avenvail.Media.Worker.dll"]
