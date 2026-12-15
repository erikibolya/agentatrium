# syntax=docker/dockerfile:1

# AgentAtrium preview image.
#
# The runtime stage intentionally uses the .NET SDK image, not the ASP.NET runtime image:
# the preview runs the seeded verify command (`dotnet build AgentAtrium.slnx`) inside the app
# container, so the SDK must be present. This is a preview trade-off; a production image should
# use mcr.microsoft.com/dotnet/aspnet and a separate verify runner.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# The build context excludes .git, so the SDK cannot derive the source revision on its own. CI
# passes the pushed commit here so the assembly informational version carries the same commit the
# worker checkouts report; without it the platform correctly reports every worker build as unknown.
ARG SOURCE_COMMIT=
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

# Restore from the project files first so source edits do not invalidate the NuGet layer.
COPY global.json AgentAtrium.slnx ./
COPY src/AgentAtrium.Core/AgentAtrium.Core.csproj src/AgentAtrium.Core/
COPY src/AgentAtrium.DesignRenderer/AgentAtrium.DesignRenderer.csproj src/AgentAtrium.DesignRenderer/
COPY src/AgentAtrium.Infrastructure/AgentAtrium.Infrastructure.csproj src/AgentAtrium.Infrastructure/
COPY src/AgentAtrium.Supervisor/AgentAtrium.Supervisor.csproj src/AgentAtrium.Supervisor/
COPY src/AgentAtrium.Web/AgentAtrium.Web.csproj src/AgentAtrium.Web/
COPY src/AgentAtrium.Worker.Core/AgentAtrium.Worker.Core.csproj src/AgentAtrium.Worker.Core/
COPY src/AgentAtrium.Worker.Headless/AgentAtrium.Worker.Headless.csproj src/AgentAtrium.Worker.Headless/
COPY src/AgentAtrium.Worker/AgentAtrium.Worker.csproj src/AgentAtrium.Worker/
COPY tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj tests/AgentAtrium.Tests/
COPY tests/AgentAtrium.UpdateProbe/AgentAtrium.UpdateProbe.csproj tests/AgentAtrium.UpdateProbe/
RUN dotnet restore AgentAtrium.slnx

COPY . .
RUN dotnet publish src/AgentAtrium.Web/AgentAtrium.Web.csproj \
        -c Release \
        -o /app/publish \
        /p:UseAppHost=false \
        ${SOURCE_COMMIT:+/p:SourceRevisionId=$SOURCE_COMMIT}
RUN dotnet publish src/AgentAtrium.DesignRenderer/AgentAtrium.DesignRenderer.csproj \
        -c Release \
        -o /app/renderer \
        /p:UseAppHost=false

# The published app must contain the Blazor framework script and the office bundle. Docker
# previously used --no-restore here, which silently omitted the framework static web assets:
# the page rendered, /_framework/blazor.web.js returned 404, and every @onclick control was dead.
RUN test -s /app/publish/wwwroot/_framework/blazor.web.js \
    && test -s /app/publish/wwwroot/js/office-pixel.js \
    && test -s /app/renderer/AgentAtrium.DesignRenderer.dll

# Design renderer support: Tailwind is rebuilt from the real source at render time, so the image
# carries Node 20 and a pre-installed CLI. It is not a renderer image; the app starts the renderer
# inside a bubblewrap namespace with a read-only source mount and no network.
FROM node:20-bookworm-slim AS tailwind
WORKDIR /opt/atrium/tailwind
COPY web/package.json web/package-lock.json ./
RUN npm ci


FROM mcr.microsoft.com/dotnet/sdk:10.0 AS runtime

# The app runs as the SDK image's existing uid/gid 1000 (`ubuntu`). Do not create a duplicate
# account: the base already owns uid 1000. A bind mount of the repository must be writable by
# this uid/gid. On Holly, either chown the mounted repo to 1000:1000 or change these args and the
# base user check below together. See deploy/preview/README.md.
ARG APP_UID=1000
ARG APP_GID=1000

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        bash \
        bubblewrap \
        ca-certificates \
        curl \
        git \
        openssh-client \
        tini \
        util-linux \
    && rm -rf /var/lib/apt/lists/* \
    && if [ "$(id -u ubuntu)" != "${APP_UID}" ] || [ "$(id -g ubuntu)" != "${APP_GID}" ]; then \
        echo "The SDK base image's ubuntu user is not ${APP_UID}:${APP_GID}; keep APP_UID/APP_GID at 1000:1000 or update the base user." >&2; \
        exit 1; \
    fi

ENV DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    HOME=/home/ubuntu \
    DesignStudio__RendererDllPath=/app/renderer/AgentAtrium.DesignRenderer.dll \
    DesignStudio__TailwindCliPath=/opt/atrium/tailwind/node_modules/.bin/tailwindcss

# Reuse the packages restored in the build stage so a verify command in a run worktree starts warm.
COPY --from=build --chown=ubuntu:ubuntu /root/.nuget/packages /home/ubuntu/.nuget/packages

# Node 20 for the Tailwind rebuild. Only the node binary and the installed CLI are copied; the
# renderer sandbox mounts the CLI read-only and never runs the app's npm tooling.
COPY --from=tailwind /usr/local/bin/node /usr/local/bin/node
COPY --from=tailwind --chown=root:root /opt/atrium/tailwind /opt/atrium/tailwind

WORKDIR /app
COPY --from=build --chown=ubuntu:ubuntu /app/publish ./
COPY --from=build --chown=ubuntu:ubuntu /app/renderer ./renderer

USER ubuntu
EXPOSE 8080

# DatabaseInitializer applies migrations on startup. Keep the start period so the first migration
# can finish before health probes count; raise it only for a large existing database.
# The healthcheck sends X-Forwarded-Proto from loopback so HTTPS redirection passes, and asserts
# an exact 200: curl --fail alone accepts 3xx redirects.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --silent --show-error --output /dev/null --write-out '%{http_code}' \
        -H 'X-Forwarded-Proto: https' http://127.0.0.1:8080/api/health | grep -q '^200$'

# tini reaps zombie processes from `dotnet` / git children. Docker's `init: true` is an
# equivalent alternative, but not both: this entrypoint already is the init process.
ENTRYPOINT ["/usr/bin/tini", "--"]
CMD ["dotnet", "AgentAtrium.Web.dll"]
