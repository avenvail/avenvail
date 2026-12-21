# syntax=docker/dockerfile:1
# Build from the repository root: docker build -f workers/transcribe/Dockerfile .
# The CUDA image (amd64): docker build --target cuda -f workers/transcribe/Dockerfile .

FROM mcr.microsoft.com/dotnet/aspnet:10.0-resolute@sha256:624589046f9171f87f3976dedc1467a3d1ae34898cf3fbe7056e7164b86271eb AS aspnet

# The .NET runtime the CUDA image copies, from the image matching its Ubuntu 24.04 base.
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS aspnet-noble

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY workers/shared/Avenvail.Workers.Shared/Avenvail.Workers.Shared.csproj workers/shared/Avenvail.Workers.Shared/
COPY workers/transcribe/Avenvail.Transcribe.Worker/Avenvail.Transcribe.Worker.csproj workers/transcribe/Avenvail.Transcribe.Worker/
RUN if [ "$TARGETARCH" = arm64 ]; then echo arm64; else echo x64; fi > /arch \
    && dotnet restore workers/transcribe/Avenvail.Transcribe.Worker/Avenvail.Transcribe.Worker.csproj -r "linux-$(cat /arch)"
COPY workers/shared/Avenvail.Workers.Shared/ workers/shared/Avenvail.Workers.Shared/
COPY workers/transcribe/models.json workers/transcribe/
COPY workers/transcribe/Avenvail.Transcribe.Worker/ workers/transcribe/Avenvail.Transcribe.Worker/
ARG VERSION=0.0.0-dev
# Whisper.net ships native libraries for every platform; only this architecture's are kept.
RUN dotnet publish workers/transcribe/Avenvail.Transcribe.Worker/Avenvail.Transcribe.Worker.csproj -c Release -o /app --no-restore \
        -r "linux-$(cat /arch)" --self-contained false -p:UseAppHost=false -p:InformationalVersion=$VERSION \
    && cd /app/runtimes && for d in *; do \
        case "$d" in "linux-$(cat /arch)") ;; noavx|cuda12) find "$d" -mindepth 1 -maxdepth 1 ! -name "linux-$(cat /arch)" -exec rm -rf {} + ;; *) rm -rf "$d" ;; esac; \
    done

FROM build AS build-cuda
ARG VERSION=0.0.0-dev
RUN dotnet restore workers/transcribe/Avenvail.Transcribe.Worker/Avenvail.Transcribe.Worker.csproj -r linux-x64 -p:TranscribeRuntime=cuda \
    && rm -rf /app && dotnet publish workers/transcribe/Avenvail.Transcribe.Worker/Avenvail.Transcribe.Worker.csproj -c Release -o /app --no-restore \
        -r linux-x64 --self-contained false -p:UseAppHost=false -p:InformationalVersion=$VERSION -p:TranscribeRuntime=cuda \
    && cd /app/runtimes && for d in *; do \
        case "$d" in linux-x64) ;; noavx|cuda12) find "$d" -mindepth 1 -maxdepth 1 ! -name linux-x64 -exec rm -rf {} + ;; *) rm -rf "$d" ;; esac; \
    done

# Runs the worker's tests against the image's ffmpeg, including whisper.cpp itself with its tiny test model:
# docker build --target test -f workers/transcribe/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute@sha256:a291396c6f8008e53f2feae3c2b1a5f6e7413207ca56b21e72536e41a6215ac1 AS test
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg libgomp1 && rm -rf /var/lib/apt/lists/*
ADD --checksum=sha256:c486fb9f14a28b1c1dc252741a431646cc573450c900b9d9c406e10294aa01e6 \
    https://raw.githubusercontent.com/ggml-org/whisper.cpp/v1.8.2/models/for-tests-ggml-tiny.bin /test-models/for-tests-ggml-tiny.bin
ENV TRANSCRIBE_TEST_MODEL=/test-models/for-tests-ggml-tiny.bin
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY workers/shared/ workers/shared/
COPY workers/transcribe/ workers/transcribe/
RUN dotnet test workers/transcribe/Avenvail.Transcribe.Worker.Tests -c Release

# NVIDIA's CUDA 12.9 base with only the cuBLAS libraries whisper.cpp needs, and the .NET runtime copied in. NVIDIA has no
# Ubuntu 26.04 base yet, so this image keeps Ubuntu 24.04 and its ffmpeg 6.1, which is enough for decoding audio.
# Without a GPU, whisper.cpp falls back to the CPU build that ships alongside.
FROM nvidia/cuda:12.9.2-base-ubuntu24.04@sha256:bb0d3cf98bade70e5bf3e15d92355d1418b9628f59b7ed853e83ea66ff20fa49 AS cuda
RUN apt-get update \
    && apt-get install -y --no-install-recommends libcublas-12-9 ffmpeg libgomp1 ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && (userdel -r ubuntu 2>/dev/null || true) \
    && groupadd --gid 1654 app && useradd --uid 1654 --gid 1654 --no-create-home --shell /usr/sbin/nologin app \
    && mkdir /models /scratch && chown 1654 /models /scratch
COPY --from=aspnet-noble /usr/share/dotnet /usr/share/dotnet
RUN ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet \
    && printf '#!/bin/sh\nexec dotnet /app/Avenvail.Transcribe.Worker.dll models "$@"\n' > /usr/local/bin/models && chmod 755 /usr/local/bin/models
ARG REVISION=""
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.source="https://github.com/avenvail/avenvail" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY LICENSE ./
COPY --chmod=755 deployments/image/healthcheck.sh /usr/local/bin/avenvail-healthcheck
COPY --from=build-cuda /app ./
ENV APP_UID=1654 \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    TRANSCRIBE_MODELS_DIRECTORY=/models \
    TRANSCRIBE_SCRATCH_DIRECTORY=/scratch \
    TRANSCRIBE_VARIANT=cuda \
    NVIDIA_VISIBLE_DEVICES=all \
    NVIDIA_DRIVER_CAPABILITIES=compute,utility
VOLUME /models /scratch
EXPOSE 8080
USER 1654
HEALTHCHECK --interval=30s --timeout=10s --start-period=20s --retries=3 CMD ["/usr/local/bin/avenvail-healthcheck", "/health"]
ENTRYPOINT ["dotnet", "Avenvail.Transcribe.Worker.dll"]

FROM aspnet
# Ubuntu 26.04's ffmpeg (8.0), as in the media worker.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg libgomp1 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir /models /scratch && chown "$APP_UID" /models /scratch \
    && printf '#!/bin/sh\nexec dotnet /app/Avenvail.Transcribe.Worker.dll models "$@"\n' > /usr/local/bin/models && chmod 755 /usr/local/bin/models
ARG REVISION=""
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.source="https://github.com/avenvail/avenvail" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY LICENSE ./
COPY --chmod=755 deployments/image/healthcheck.sh /usr/local/bin/avenvail-healthcheck
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    TRANSCRIBE_MODELS_DIRECTORY=/models \
    TRANSCRIBE_SCRATCH_DIRECTORY=/scratch \
    TRANSCRIBE_VARIANT=cpu
VOLUME /models /scratch
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=20s --retries=3 CMD ["/usr/local/bin/avenvail-healthcheck", "/health"]
ENTRYPOINT ["dotnet", "Avenvail.Transcribe.Worker.dll"]
