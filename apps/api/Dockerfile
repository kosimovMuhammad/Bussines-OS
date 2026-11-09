# syntax=docker/dockerfile:1
# BusinessOS API. Build context is this folder (apps/api):
#   docker build -t businessos-api apps/api
# The full stack (postgres + api + web) is started from the frontend repo's docker-compose.yml.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, from the project files only, so source edits do not invalidate the package layer.
COPY Domain/Domain.csproj Domain/
COPY Application/Application.csproj Application/
COPY Infrastructure/Infrastructure.csproj Infrastructure/
COPY WebApi/WebApi.csproj WebApi/
RUN dotnet restore WebApi/WebApi.csproj

COPY Domain/ Domain/
COPY Application/ Application/
COPY Infrastructure/ Infrastructure/
COPY WebApi/ WebApi/
RUN dotnet publish WebApi/WebApi.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false


FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# ffmpeg: voice notes are transcoded to the format Telegram/WhatsApp accept (the API warns at startup and turns
# voice sending off when it is missing). curl: container health check. Build with --build-arg INSTALL_FFMPEG=false
# for a smaller image if you do not need voice messages.
ARG INSTALL_FFMPEG=true
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl $([ "$INSTALL_FFMPEG" = "true" ] && echo ffmpeg) \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

# App_Data holds local uploads (only used outside S3 mode); logs/ is the development file log.
RUN mkdir -p /app/App_Data /app/logs && chown -R app:app /app/App_Data /app/logs
VOLUME ["/app/App_Data"]

# The base image already defines the unprivileged "app" user and listens on 8080.
USER app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

HEALTHCHECK --interval=15s --timeout=5s --start-period=30s --retries=5 \
    CMD curl -fsS http://localhost:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "WebApi.dll"]
