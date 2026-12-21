# syntax=docker/dockerfile:1
# Build from the repository root: docker build -f workers/ocr/Dockerfile .

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY workers/shared/Avenvail.Workers.Shared/Avenvail.Workers.Shared.csproj workers/shared/Avenvail.Workers.Shared/
COPY workers/ocr/Avenvail.Ocr.Worker/Avenvail.Ocr.Worker.csproj workers/ocr/Avenvail.Ocr.Worker/
RUN if [ "$TARGETARCH" = arm64 ]; then echo linux-arm64; else echo linux-x64; fi > /rid \
    && dotnet restore workers/ocr/Avenvail.Ocr.Worker/Avenvail.Ocr.Worker.csproj -r "$(cat /rid)"
COPY workers/shared/Avenvail.Workers.Shared/ workers/shared/Avenvail.Workers.Shared/
COPY workers/ocr/Avenvail.Ocr.Worker/ workers/ocr/Avenvail.Ocr.Worker/
ARG VERSION=0.0.0-dev
RUN dotnet publish workers/ocr/Avenvail.Ocr.Worker/Avenvail.Ocr.Worker.csproj -c Release -o /app --no-restore \
    -r "$(cat /rid)" --self-contained false -p:UseAppHost=false -p:InformationalVersion=$VERSION

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4
# Tesseract language codes, separated by spaces, such as "eng deu chi_sim".
ARG OCR_LANGUAGES="eng"
RUN apt-get update \
    && apt-get install -y --no-install-recommends tesseract-ocr \
       $(for code in $OCR_LANGUAGES; do echo "tesseract-ocr-$(echo "$code" | tr _ -)"; done) \
    && rm -rf /var/lib/apt/lists/*
ARG REVISION=""
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.source="https://github.com/avenvail/avenvail" \
      org.opencontainers.image.revision="$REVISION"
WORKDIR /app
COPY LICENSE ./
COPY --chmod=755 deployments/image/healthcheck.sh /usr/local/bin/avenvail-healthcheck
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080 \
    OCR_TEMP_DIRECTORY=/tmp/avenvail-ocr \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=20s --retries=3 CMD ["/usr/local/bin/avenvail-healthcheck", "/health"]
ENTRYPOINT ["dotnet", "Avenvail.Ocr.Worker.dll"]
