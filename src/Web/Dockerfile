# Build with repository root as the Docker context.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY . .
RUN dotnet restore src/Web/Web.csproj
RUN dotnet publish src/Web/Web.csproj --no-restore -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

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
