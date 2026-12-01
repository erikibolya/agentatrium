# syntax=docker/dockerfile:1

# AgentAtrium preview image.
#
# The runtime stage intentionally uses the .NET SDK image, not the ASP.NET runtime image:
# the preview runs the seeded verify command (`dotnet build AgentAtrium.slnx`) inside the app
# container, so the SDK must be present. This is a preview trade-off; a production image should
# use mcr.microsoft.com/dotnet/aspnet and a separate verify runner.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

# Restore from the project files first so source edits do not invalidate the NuGet layer.
COPY global.json AgentAtrium.slnx ./
COPY src/AgentAtrium.Core/AgentAtrium.Core.csproj src/AgentAtrium.Core/
COPY src/AgentAtrium.Infrastructure/AgentAtrium.Infrastructure.csproj src/AgentAtrium.Infrastructure/
COPY src/AgentAtrium.Supervisor/AgentAtrium.Supervisor.csproj src/AgentAtrium.Supervisor/
COPY src/AgentAtrium.Web/AgentAtrium.Web.csproj src/AgentAtrium.Web/
COPY tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj tests/AgentAtrium.Tests/
RUN dotnet restore AgentAtrium.slnx

COPY . .
RUN dotnet publish src/AgentAtrium.Web/AgentAtrium.Web.csproj \
        -c Release \
        -o /app/publish \
        --no-restore \
        /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS runtime

# The app runs as a non-root user. A bind mount of the repository must be writable by this
# uid/gid. On Holly, either chown the mounted repo root to 1000:1000 or set APP_UID/APP_GID
# (and compose `user:`) to the owner of /mnt/user/Development/repos. See deploy/preview/README.md.
ARG APP_UID=1000
ARG APP_GID=1000

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        bash \
        ca-certificates \
        curl \
        git \
        openssh-client \
        tini \
    && rm -rf /var/lib/apt/lists/* \
    && if ! getent group "${APP_GID}" > /dev/null; then groupadd --gid "${APP_GID}" atrium; fi \
    && useradd --uid "${APP_UID}" --gid "${APP_GID}" --create-home --shell /bin/bash --non-unique atrium

ENV DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    HOME=/home/atrium

# Reuse the packages restored in the build stage so a verify command in a run worktree starts warm.
COPY --from=build --chown=atrium:atrium /root/.nuget/packages /home/atrium/.nuget/packages

WORKDIR /app
COPY --from=build --chown=atrium:atrium /app/publish ./

USER atrium
EXPOSE 8080

# DatabaseInitializer applies migrations on startup. Keep the start period so the first migration
# can finish before health probes count; raise it only for a large existing database.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --fail --silent --show-error http://127.0.0.1:8080/api/health || exit 1

# tini reaps zombie processes from `dotnet` / git children. Docker's `init: true` is an
# equivalent alternative, but not both: this entrypoint already is the init process.
ENTRYPOINT ["/usr/bin/tini", "--"]
CMD ["dotnet", "AgentAtrium.Web.dll"]
