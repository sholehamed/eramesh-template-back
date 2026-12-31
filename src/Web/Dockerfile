# Build with repository root as the Docker context.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_CONFIGURATION=Release
# Public HTTPS package source; override at build time for regional mirrors.
ARG NUGET_SOURCE=https://api.nuget.org/v3/index.json
WORKDIR /src
COPY . .
# Keep source-specific caches separate; restore and publish in the same step.
RUN --mount=type=cache,id=eramesh-nuget,target=/root/.nuget/build-cache,sharing=locked \
    set -eu; \
    case "$NUGET_SOURCE" in https://*) ;; *) echo "NUGET_SOURCE must use HTTPS" >&2; exit 1 ;; esac; \
    cache_key="$(printf %s "$NUGET_SOURCE" | sha256sum | cut -d " " -f 1)"; \
    export NUGET_PACKAGES="/root/.nuget/build-cache/$cache_key/packages"; \
    export NUGET_HTTP_CACHE_PATH="/root/.nuget/build-cache/$cache_key/http"; \
    dotnet restore src/Web/Web.csproj --source "$NUGET_SOURCE"; \
    dotnet publish src/Web/Web.csproj --no-restore -c "$BUILD_CONFIGURATION" -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
# CAPTCHA uses SkiaSharp's no-dependencies native build. Install a real
# redistributable font and verify its path; do not rely on fontconfig/Arial.
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends fonts-dejavu-core \
    && test -r /usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf \
    && rm -rf /var/lib/apt/lists/*
EXPOSE 8080
USER $APP_UID
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Web.dll"]
