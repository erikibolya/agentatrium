# syntax=docker/dockerfile:1
#
# Optional renderer image for DesignStudio:Isolation=docker.
#
# The default deployment uses bubblewrap inside the app container (no Docker socket). This image
# is the alternative when the host allows a sibling container but not user namespaces. It contains
# the .NET SDK (the project is built inside the sandbox) and the Tailwind CLI used to rebuild the
# stylesheet from the real source tree. The app mounts the renderer DLL and the source tree
# read-only, and mounts only the output directory writable.

FROM node:20-bookworm-slim AS tailwind
WORKDIR /opt/atrium/tailwind
COPY web/package.json web/package-lock.json ./
RUN npm ci

FROM mcr.microsoft.com/dotnet/sdk:10.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates tini util-linux \
    && rm -rf /var/lib/apt/lists/*

COPY --from=tailwind /usr/local/bin/node /usr/local/bin/node
COPY --from=tailwind /opt/atrium/tailwind /opt/atrium/tailwind

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/tmp \
    DOTNET_CLI_HOME=/tmp/dotnet \
    DesignStudio__TailwindCliPath=/opt/atrium/tailwind/node_modules/.bin/tailwindcss

# The renderer DLL and its dependencies are mounted at /renderer by the adapter.
WORKDIR /work
ENTRYPOINT ["/usr/bin/tini", "--"]
CMD ["dotnet", "/renderer/AgentAtrium.DesignRenderer.dll"]
